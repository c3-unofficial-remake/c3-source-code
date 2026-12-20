--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Walls, as players lay them in a peace (the tournament replays): a front
-- between the town and the nearest enemy, about a fifth of the way to it,
-- of straight lines along the map's axes that run out to the map's edge or
-- to a stretch of ground no wall stands on, laid in the peace's last minutes by a small
-- crew while the town keeps training its army. The front here is an L whose
-- corner faces the enemy: its two arms cut the town's corner of the map off
-- from it. Its length is what players lay in such a peace; once laid, the
-- enemy's way to the town is asked for and a hole it goes through in an arm
-- is filled. The wall is wood; where resources are millions and the peace is
-- long it is stone, many times wood's work. A gate stands in the arm nearer
-- the way to the enemy; gates are opened for the town's own and shut when
-- enemies come near, since the game opens them for nobody, and a breach or a
-- damaged piece is mended once the enemy is gone. Players wall in the peace
-- in only a share of games, more the longer the peace, so that is drawn per
-- game; a town that did not wall then lays its front late in the game.
local Enums = require "@lib/enums"
local Usage = Enums.ObjectUsage
local vec = require "@lib/vec"
local world = require "@pkg/world"
local grid = require "@pkg/grid"
type Point = world.Point
local personality = require "@pkg/strategy/personality"
type Entity = world.Entity
local units = require "@pkg/units"
local switch = require "@pkg/switch"
local opening = require "@pkg/opening"
local lines = require "@pkg/economy/lines"
local workers = require "@pkg/economy/workers"
local orders = require "@pkg/war/orders"

local walls = {
   -- Wall cells ordered so far.
   cells = 0,
   -- Whether the enemy's way to the town is closed, the front's corner's
   -- distance from home, and the gates by id.
   closed = false,
   radius = 0,
   gates = {} :: { [number]: Point },
   -- An enemy gun or grenadier at the wall, which the town's forces go out
   -- for.
   breacher = nil :: Point?,
}

-- The share of games players wall in the peace, by its length in minutes
-- (the tournament replays), and the share of the peace after which the
-- town starts. Players start 4 to 6 minutes before it ends and reach peace
-- end with a fifth fewer soldiers than those who do not wall; a later start
-- keeps the army's loss small.
local PEACE_RATES = { { minutes = 15, share = 0.97 }, { minutes = 10, share = 0.53 } }
-- Early walls are drawn at this share of the players' rate. A town walled
-- in the peace matched its rival's army at peace end and still lost more
-- of the later fights against a town that did not wall, so they are off.
local EARLY_SCALE = 0
local START_SHARE = 0.7
-- A town that did not wall in the peace lays a front this long after peace
-- ends, of this many cells; at millions it is stone.
local LATE_AFTER = 12 * 60
local LATE_CELLS = 200
-- Before peace ends the wall is wood: stone takes many times wood's work
-- and did not stand by then. At millions players add stone lines this long
-- after peace ends, further out than the wood, about half its length.
local STONE_AFTER = 12 * 60
local STONE_OUT = 4
local STONE_SHARE = 0.5
-- The front's corner: a share of the way to the enemy, and no nearer the
-- town than its farthest building within reach of home plus a margin (a
-- wall among the buildings is refused).
local AHEAD_SHARE = 0.2
local CORNER_SEARCH = 20
local TOWN_MARGIN = 10
local TOWN_REACH = 90
-- The cells laid: so many for each minute of peace past the first few,
-- within bounds, about two thirds of what players lay, as the town starts
-- later; and the cells one order lays.
local CELLS_A_MINUTE = 22
local PEACE_UNWALLED = 5.5
local CELLS_LEAST, CELLS_MOST = 100, 300
local LINE_MOST = 48
-- The crew: players keep 5 to 7 on walls and finish about two thirds of
-- the front by peace's end; stone takes more. Each hand is a gatherer the
-- army's training misses, so the town keeps the fewest.
local HANDS = 5
-- After peace a town short of peasants still lays its front with this
-- many: the economy keeps the rest of its hands.
local SHORT_HANDS = 3
local STONE_HANDS = 12
-- Past those, the crew grows with the work left, a piece's building time
-- and a step to the next each, to finish it within so long: a long front
-- left to three hands stood half sites for the rest of the game. It takes
-- at most a share of the town's peasants, a smaller one while the town is
-- short of them, and a front that share cannot finish within the longer
-- time waits until the town has grown.
local FINISH_SECONDS = 5 * 60
local START_SECONDS = 10 * 60
local STEP_SECONDS = 4
local CREW_SHARE = 0.15
local SHORT_SHARE = 0.08
-- A hand with nothing to build is given so many sites, nearest first; the
-- crew is looked at once in so long; and a site its hands left so many
-- times, alive and with no progress made, is one no hand reaches, left to
-- stand as it is.
local SITES_A_HAND = 4
local FINISH_EVERY = 3
local SITE_ORDERS = 3
local ORDER_SECONDS = 10
-- A laid line is looked at this long after it is ordered: its cells with no
-- piece were refused and leave the plan.
local SETTLE_SECONDS = 60
-- Holes: where the enemy's way crosses an arm, its cells this many each
-- side are laid again, and an arm the way goes round goes on this far past
-- it; a way through a gate is no hole, the gate shuts against enemies.
local PATCH_SIDE = 4
-- A hole is looked for this many cells along the arm each side of where
-- the enemy's way crosses it.
local HOLE_SEARCH = 16
local PATCHES_A_SPOT = 2
-- A spot patched that often is tried again after so long: its hole was
-- often a stretch still being built or units standing in it, gone since.
local PATCH_AGAIN = 3 * 60
-- Units in a hole are sent inside, at most once in so long, and its cells
-- asked for so long after.
local CLEAR_AGAIN = 30
local CLEAR_SECONDS = 5
local GATE_GAP = 5
-- The gate stands this many cells along the arm from the corner, on a
-- piece at most so far from where it was wished: nearer than the corner,
-- which takes no gate, so an arm not yet laid does not take the other's.
local GATE_ALONG = 8
local GATE_REACH = 6
-- Gates: the most, how long before peace ends they are raised, how near a
-- gate an enemy soldier shuts it, and how long the way must stay clear
-- before it opens again. Own numbers at the gate never open it: an army
-- walking in with the town's own takes the pieces inside. A gate shuts
-- only for an enemy at the wall: shut any earlier, it keeps the town's
-- own hands and reinforcements out for most of a fight.
local GATES_MOST = 6
local GATE_LEAD = 90
local GATE_DANGER = 12
-- Own peasants working beyond the front, at least so many along a stretch
-- of an arm this long, ask for a gate there.
local TRAFFIC_HANDS = 3
local TRAFFIC_STRETCH = 20
local GATE_CLEAR_SECONDS = 10
-- A gate shuts at once for an enemy at the wall, and opens only once the
-- way stayed clear so long and it has stood shut at least so long: a gate
-- that answered every enemy coming and going opened and shut over and
-- over, and one slow to shut let a rider through.
local GATE: switch.Timing = { leave_after = GATE_CLEAR_SECONDS, least_on = 20 }
-- The crew goes back to the town once it had no work on the wall for so
-- long: let go after each piece mended, it was taken again for the next.
local CREW: switch.Timing = { leave_after = 30 }
-- With a gate open the way is asked with the gates shut once in so long
-- after the front changed (a line laid, a piece lost), the gates kept shut
-- so long for it: asked every so long whatever changed, every gate shut
-- and opened again each minute of the match.
local RESEAL_SECONDS = 60
local ASK_SECONDS = 6
-- A breach is mended once no enemy stands this near it.
local MEND_CLEAR = 20
-- Enemy guns and grenadiers this far beyond the front draw a sortie.
local BREACHER_REACH = 45
-- Routes end this far from a town centre, on open ground.
local OFF_CENTRE = 14
local TASK = "wall"

-- A line of a front (the town's front or a choke) and whether it is that
-- front's closing cell.
type Line = { x: { number }, z: { number }, definition: string?, front: string?, closing: boolean? }
type Wish = {
   x: number,
   z: number,
   host: number?,
   asked: number,
   done: boolean,
   front: string?,
   refused: { [number]: boolean }?,
   origin: Point?,
   waiting: number?,
}
-- A gate research that brought no gate in this long is tried on another
-- piece, and one not running so long after it was ordered was refused: the
-- menu offers the gate on every piece, but the server builds it only on a
-- finished straight piece between two like it. A refused piece is not asked
-- again, or the town walls itself in waiting for it.
local GATE_WAIT = 45
local GATE_REFUSED = 3
-- A front's closing cell waits for a gate of that front: closed without
-- one, it shuts the town's own in. It stands at least this far from the
-- front's wished gates, past the neighbours a gate needs finished.
local CLOSING_CLEAR = 2
local definition_name: string? = nil
local usage: C3ObjectUsage = Usage.WeakWall
local started = false
local stoned = false
local enemy: Point? = nil
local planned: { [number]: Point } = {}
local queue: { Line } = {}
local laid: { { line: Line, at: number } } = {}
-- The line each laid cell runs along, as the server picks its piece's
-- shape from the order: the step to its neighbours, or false at a bend. A
-- one-cell order runs along x whatever its arm.
local shapes: { [number]: string | false } = {}
local ordered_at = -math.huge
local waited = ""
local wishes: { Wish } = {}
local gate_names: { [string]: boolean } = {}
local opened: { [number]: boolean } = {}
-- Each gate's switch: on while it keeps the enemy out.
local shut: { [number]: switch.Switch } = {}
local crew_kept = switch.new()
local crew_worked = false
local breaches: { { x: number, z: number, at: number } } = {}
local patches: { [number]: number } = {}
local patched_at: { [number]: number } = {}
local cleared: { [number]: number } = {}
local mended, breached, dropped, refused = 0, 0, 0, 0
local last_tick = 0
local gates_at = -math.huge
local sealed_at = -math.huge
-- The front's changes, and how many it had when the way was last asked.
local front_changes = 0
local asked_changes = -1
local asking_until = -math.huge

local function key(x: number, z: number): number
   return (x + 4096) * 8192 + (z + 4096)
end

local function peace_end(): number
   return c3.rules.peace_end_tick / c3.turn().ticks_per_second
end

-- Whether ground is another landmass's, beyond water from the home's: a
-- cell the coarse map calls water is not, as walls stand on its shore.
local function foreign_ground(point: Point, land: number): boolean
   local map = c3.map
   local column = math.floor((point.x - map.origin.x) / map.cell_size)
   local row = math.floor((point.z - map.origin.z) / map.cell_size)
   if column < 0 or row < 0 or column >= map.columns or row >= map.rows then
      return true
   end
   local index = row * map.columns + column
   return buffer.readu8(map.cells, index) ~= 1 and buffer.readi32(map.regions, index * 4) ~= land
end

-- Whether a wall stands at a point: on the home landmass and on ground that
-- holds buildings.
local function wall_ground(point: Point, land: number): boolean
   local map = c3.map
   local column = math.floor((point.x - map.origin.x) / map.cell_size)
   local row = math.floor((point.z - map.origin.z) / map.cell_size)
   if column < 0 or row < 0 or column >= map.columns or row >= map.rows then
      return false
   end
   local index = row * map.columns + column
   return buffer.readu8(map.cells, index) == 0 and buffer.readi32(map.regions, index * 4) == land
end

local function usage_of(name: string): C3ObjectUsage?
   local found = c3.data.definitions[name]
   return if found then found.object.usage else nil
end

local function is_gate(name: string): boolean
   return gate_names[name] == true
end

-- Whether an own object is a piece of the wall or one of its gates.
function walls.piece(name: string): boolean
   local kind = usage_of(name)
   return kind == Usage.WeakWall or kind == Usage.HardWall or is_gate(name)
end

-- The wall definition of a material on a builder's menu.
local function find_definition(wanted: C3ObjectUsage): string?
   local builder = world.peasants[1]
   local menu = builder and c3.own.menu(builder.id, true)
   if menu == nil then
      return nil
   end
   for _, entry in menu.options do
      local name = entry and (entry.command_definition or entry.definition)
      local fact = entry and world.fact_of(entry.definition)
      if name and fact and fact.usage == wanted then
         return name
      end
   end
   return nil
end

-- The front: its corner, the signs pointing from the town to the enemy,
-- and its two arms as lines of cells from the corner out.
local corner: Point? = nil
local sx, sz = 1, 1

-- Whether a point lies on the town's side of the front.
function walls.inside(point: Point): boolean
   local at = corner
   if at == nil then
      return false
   end
   return (point.x - at.x) * sx < 0 and (point.z - at.z) * sz < 0
end

-- Where a force holds against a threat beyond the front: on the town's side
-- of the arm nearer the threat, so many cells in.
function walls.behind(point: Point, depth: number): Point?
   local at = corner
   if at == nil or walls.inside(point) then
      return nil
   end
   -- The arm that faces the threat: the one along x faces along z.
   local beyond_z = (point.z - at.z) * sz >= 0
   local beyond_x = (point.x - at.x) * sx >= 0
   local x, z = point.x, point.z
   if beyond_z and (not beyond_x or math.abs(point.z - at.z) >= math.abs(point.x - at.x)) then
      z = at.z - sz * depth
      if (x - at.x) * sx >= 0 then
         x = at.x - sx * depth
      end
   else
      x = at.x - sx * depth
      if (z - at.z) * sz >= 0 then
         z = at.z - sz * depth
      end
   end
   return world.ground { x = x, z = z }
end

-- Where soldiers stand to keep the wall's pieces near threats from being
-- taken: on the town's side of each planned cell within reach of a threat,
-- so many cells in, one point in every spacing along the wall.
function walls.guard_points(
   threats: { Point },
   reach: number,
   depth: number,
   spacing: number
): { Point }
   local at = corner
   local points: { Point } = {}
   if at == nil or #threats == 0 then
      return points
   end
   local cells: { Point } = {}
   for _, cell in planned do
      for _, threat in threats do
         if world.distance(cell, threat) <= reach then
            cells[#cells + 1] = cell
            break
         end
      end
   end
   -- Along the arms in order, so that each point taken spaces the next.
   table.sort(cells, function(a: Point, b: Point): boolean
      if a.x ~= b.x then
         return a.x < b.x
      end
      return a.z < b.z
   end)
   for _, cell in cells do
      -- A cell on the arm along x has the town on its z side; one on the
      -- arm along z on its x side; the corner on both.
      local off_x, off_z = math.abs(cell.x - at.x), math.abs(cell.z - at.z)
      local ix = if off_x <= off_z then -sx else 0
      local iz = if off_z <= off_x then -sz else 0
      local scale = depth / math.sqrt(ix * ix + iz * iz)
      local point = { x = cell.x + 0.5 + ix * scale, z = cell.z + 0.5 + iz * scale }
      local near = false
      for _, taken in points do
         if world.distance(taken, point) < spacing then
            near = true
            break
         end
      end
      if not near then
         points[#points + 1] = world.ground(point)
      end
   end
   return points
end

-- Own soldiers on the wall's line keep its cells from being laid: a post
-- this near a planned cell stands so many cells inside it instead.
local CLEARANCE = 3
local CLEAR_DEPTH = 6

local function planned_near(point: Point, reach: number): Point?
   local best: Point?, least = nil, math.huge
   local x0, z0 = math.floor(point.x), math.floor(point.z)
   for dx = -reach, reach do
      for dz = -reach, reach do
         local cell = planned[key(x0 + dx, z0 + dz)]
         if cell then
            local far = world.distance({ x = cell.x + 0.5, z = cell.z + 0.5 }, point)
            if far <= reach and far < least then
               best, least = cell, far
            end
         end
      end
   end
   return best
end

-- A point clear of the wall's line: so many cells inside the planned cell
-- it stands by, or the point itself.
local function inside_of(cell: Point, front: Point): Point
   local off_x, off_z = math.abs(cell.x - front.x), math.abs(cell.z - front.z)
   local ix = if off_x <= off_z then -sx else 0
   local iz = if off_z <= off_x then -sz else 0
   local scale = CLEAR_DEPTH / math.sqrt(ix * ix + iz * iz)
   return world.ground {
      x = math.floor(cell.x) + 0.5 + ix * scale,
      z = math.floor(cell.z) + 0.5 + iz * scale,
   }
end

function walls.off_wall(point: Point): Point
   local at = corner
   if at == nil then
      return point
   end
   local cell = planned_near(point, CLEARANCE)
   return if cell then inside_of(cell, at) else point
end

-- Towers by the front stand inside it, so many cells in, beside each
-- standing gate so many cells along the arm, on whichever side stays inside
-- the front, then along each arm every so many cells, where no gate's way
-- passes: a gate waits for the pieces round it to stand, some fronts never
-- get one, and a tower by the wall still keeps its enemy off it. The
-- corner takes none: each arm's gate is wished near it. A tower keeps off
-- the wall's planned cells, the closing cells among them, and off the way
-- through a gate, standing or still wished: on either, the town walls
-- itself in. A wished gate may yet go up on any piece so far from where it
-- was first wished (GATE_REACH), so its way is kept that much wider; a gate
-- is not raised on a piece whose way a tower stands in, and a gate the
-- town's traffic asks for where towers stand is wished further along the
-- arm.
local TOWER_DEPTH = 6
local TOWER_ALONG = 9
local TOWER_LINE_CLEAR = 4
-- A gate's way: so many cells either side of it, and so many in from it.
local TOWER_GATE_CLEAR = 7
local TOWER_GATE_WAY = 12
-- Arm towers: the first so far from the corner, the next each so much
-- further, and only by cells of the front that are laid this near.
local TOWER_ARM_FIRST = 14
local TOWER_ARM_STEP = 22
local TOWER_ARM_MOST = 4
local TOWER_ON_FRONT = 4

-- Whether a point lies within so many cells of the front's planned cells.
function walls.near_front(point: Point, reach: number): boolean
   return planned_near(point, reach) ~= nil
end

-- Whether a point lies on a gate's way into the town, or near the gate,
-- with so much more room either side.
local function on_gate_way(gate: Point, point: Point, slack: number): boolean
   local clear = TOWER_GATE_CLEAR + slack
   if world.distance(gate, point) < clear then
      return true
   end
   local at = corner
   if at == nil then
      return false
   end
   local on_x = math.abs(gate.x - at.x) >= math.abs(gate.z - at.z)
   local along = if on_x then point.x - gate.x else point.z - gate.z
   local depth = if on_x then (gate.z - point.z) * sz else (gate.x - point.x) * sx
   return math.abs(along) < clear and depth > 0 and depth < TOWER_GATE_WAY + slack
end

-- Whether a tower may stand at a point by the front.
function walls.tower_ground(point: Point): boolean
   if not walls.inside(point) or planned_near(point, TOWER_LINE_CLEAR) then
      return false
   end
   for _, gate in walls.gates do
      if on_gate_way(gate, point, 0) then
         return false
      end
   end
   for _, wish in wishes do
      -- A gate just raised joins the gates at the next pass over them.
      local slack = if wish.done then 0 else GATE_REACH
      local at = if wish.done then wish else wish.origin or wish
      if (not wish.done or wish.host) and on_gate_way(at, point, slack) then
         return false
      end
   end
   return true
end

-- Whether an own tower, standing or being built, stands on the way a gate
-- at a point would open.
local function tower_in_way(at: Point): boolean
   for _, list in { world.standing(world.ROLE.tower), world.unfinished(world.ROLE.tower) } do
      for _, tower in list do
         if on_gate_way(at, tower, 0) then
            return true
         end
      end
   end
   return false
end

-- Whether the front is laid: every line ordered but the closing cells,
-- which wait for a gate. Its lines no longer move.
function walls.laid(): boolean
   if corner == nil then
      return false
   end
   for _, line in queue do
      if not line.closing then
         return false
      end
   end
   return true
end

-- Where towers go by a laid front: beside its standing gates first, an
-- enemy at the wall comes for them, then along its arms from the corner
-- out.
function walls.tower_spots(): { Point }
   local at = corner
   local spots: { Point } = {}
   if at == nil or not walls.laid() then
      return spots
   end
   local function offer(x: number, z: number)
      local point = { x = x, z = z }
      if walls.tower_ground(point) then
         spots[#spots + 1] = point
      end
   end
   for _, gate in walls.gates do
      -- A gate on the arm along x has the town on its z side.
      local on_x = math.abs(gate.x - at.x) >= math.abs(gate.z - at.z)
      local ix, iz = if on_x then 0 else -sx, if on_x then -sz else 0
      local ax, az = if on_x then 1 else 0, if on_x then 0 else 1
      for _, side in { 1, -1 } do
         offer(
            gate.x + ix * TOWER_DEPTH + ax * side * TOWER_ALONG,
            gate.z + iz * TOWER_DEPTH + az * side * TOWER_ALONG
         )
      end
   end
   for step = 0, TOWER_ARM_MOST - 1 do
      local along = TOWER_ARM_FIRST + step * TOWER_ARM_STEP
      for _, arm in { { x = at.x - sx * along, z = at.z }, { x = at.x, z = at.z - sz * along } } do
         if planned_near(arm, TOWER_ON_FRONT) then
            offer(
               if arm.z == at.z then arm.x else at.x - sx * TOWER_DEPTH,
               if arm.z == at.z then at.z - sz * TOWER_DEPTH else arm.z
            )
         end
      end
   end
   return spots
end

-- Sends own soldiers and free hands standing in a hole inside the wall;
-- how many went.
local function clear_hole(at: Point): number
   local rows =
      c3.own.objects { at = vec.xz(at.x, at.z), radius = PATCH_SIDE + CLEARANCE, limit = 64 }
   local ids: { number } = {}
   for row = 1, rows.count do
      local found = c3.data.definitions[world.name(rows:definition(row))]
      local id = rows:id(row)
      if found == nil or found.object.building or units.owner(id) == TASK then
         continue
      end
      ids[#ids + 1] = id
   end
   if #ids > 0 then
      orders.move(ids, inside_of(at, corner :: Point), true)
   end
   return #ids
end

local function front_corner(): Point
   local home, target = world.home, enemy :: Point
   local town = 0
   for _, list in world.buildings do
      for _, building in list do
         local dx, dz = math.abs(building.x - home.x), math.abs(building.z - home.z)
         if math.max(dx, dz) <= TOWN_REACH and not building.mine then
            town = math.max(town, dx, dz)
         end
      end
   end
   sx = if target.x >= home.x then 1 else -1
   sz = if target.z >= home.z then 1 else -1
   local ahead =
      math.max(town + TOWN_MARGIN, world.distance(home, target) * AHEAD_SHARE / math.sqrt(2))
   -- The corner moves along the diagonal, out first, to ground a wall takes.
   local land = world.landmass(home)
   for shift = 0, CORNER_SEARCH do
      for _, sign in { 1, -1 } do
         local at = ahead + shift * sign
         local point =
            { x = math.floor(home.x + sx * at) + 0.5, z = math.floor(home.z + sz * at) + 0.5 }
         if wall_ground(point, land) then
            return point
         end
      end
   end
   return { x = math.floor(home.x + sx * ahead) + 0.5, z = math.floor(home.z + sz * ahead) + 0.5 }
end

-- A line as the game would lay it: its cells asked for with the server's
-- own placement rule before the order, cells it refuses walked round.
local Placement = Enums.ConstructionPlacementResult
local function adjacent(a: { number }, b: { number }): boolean
   return math.max(math.abs(a[1] - b[1]), math.abs(a[2] - b[2])) == 1
end

-- The query asks only a line whose every cell is next to the one before.
local function answers(definition: number, cells: { { number } }): { C3ConstructionPlacementResult }
   local wall: { vector } = {}
   for index, cell in cells do
      if index > 1 and not adjacent(cells[index - 1], cell) then
         return {}
      end
      wall[#wall + 1] = vec.xz(cell[1], cell[2])
   end
   local rows = c3.query.placement { definition = definition, wall = wall }
   local out: { C3ConstructionPlacementResult } = {}
   for index = 1, rows.count do
      out[index] = rows:placement(index)
   end
   return out
end

local function fits(answer: C3ConstructionPlacementResult?): boolean
   return answer == Placement.Valid or answer == Placement.WallExists
end

-- A run of refused cells is walked round: the run moves so many cells
-- across the line, joined to the cells either side by short legs square
-- to it, the nearest offset that fits: pieces that touch only at a corner
-- leave a gap soldiers walk through. A refused cell left out is a hole the enemy
-- walks through wherever the ground beside it is open; a run longer than
-- the most is rock or water that closes the way itself.
local DETOUR_OFFSETS = { 1, -1, 2, -2, 3, -3, 5, -5 }
local DETOUR_DEPTH = 5
local DETOUR_RUN_MOST = 12

local function detour(
   definition: number,
   cells: { { number } },
   from: number,
   to: number,
   before: { number }?,
   along_x: boolean
): { { number } }?
   local after = cells[to + 1]
   if to - from + 1 > DETOUR_RUN_MOST then
      return nil
   end
   local function moved(cell: { number }, by: number): { number }
      return if along_x then { cell[1], cell[2] + by } else { cell[1] + by, cell[2] }
   end
   for _, offset in DETOUR_OFFSETS do
      local sign, depth = math.sign(offset), math.abs(offset)
      local path: { { number } } = {}
      if before then
         for step = 1, depth do
            path[#path + 1] = moved(before, sign * step)
         end
      end
      for index = from, to do
         path[#path + 1] = moved(cells[index], offset)
      end
      if after then
         for step = depth, 1, -1 do
            path[#path + 1] = moved(after, sign * step)
         end
      end
      local window: { { number } } = {}
      if before then
         window[1] = before
      end
      for _, cell in path do
         window[#window + 1] = cell
      end
      if after then
         window[#window + 1] = after
      end
      local result = answers(definition, window)
      local ok = #result == #window
      local first = if before then 2 else 1
      for index = first, first + #path - 1 do
         if not fits(result[index]) then
            ok = false
         end
      end
      if ok then
         return path
      end
   end
   return nil
end

local function fitted(line: Line): { Line }
   local definition = world.index(line.definition or definition_name)
   if definition == nil or #line.x == 0 then
      return { line }
   end
   local cells: { { number } } = {}
   for index = 1, #line.x do
      cells[index] = { line.x[index], line.z[index] }
   end
   local along_x = #cells < 2 or cells[1][2] == cells[#cells][2]
   local result = answers(definition, cells)
   local out: { { number } } = {}
   local index = 1
   while index <= #cells do
      if fits(result[index]) then
         out[#out + 1] = cells[index]
         index += 1
         continue
      end
      local last = index
      while last < #cells and not fits(result[last + 1]) do
         last += 1
      end
      local path = detour(definition, cells, index, last, out[#out], along_x)
      if path then
         for at = index, last do
            planned[key(cells[at][1], cells[at][2])] = nil
         end
         for _, cell in path do
            out[#out + 1] = cell
            planned[key(cell[1], cell[2])] = { x = cell[1], z = cell[2] }
         end
      else
         -- Left out: the cells after it start a line of their own.
         for at = index, last do
            out[#out + 1] = { cells[at][1], cells[at][2], 0 }
         end
      end
      index = last + 1
   end
   -- The whole line asked once more, each part on its own: a cell refused
   -- now is left out.
   local lines: { Line } = {}
   local current: Line = { x = {}, z = {}, definition = line.definition, front = line.front }
   local parts: { { { number } } } = { {} }
   for _, cell in out do
      if cell[3] == 0 then
         planned[key(cell[1], cell[2])] = nil
         refused += 1
         if #parts[#parts] > 0 then
            parts[#parts + 1] = {}
         end
      else
         local part = parts[#parts]
         if #part > 0 and not adjacent(part[#part], cell) then
            parts[#parts + 1] = {}
            part = parts[#parts]
         end
         part[#part + 1] = cell
      end
   end
   for _, part in parts do
      if #part == 0 then
         continue
      end
      local answer = answers(definition, part)
      for at, cell in part do
         if fits(answer[at]) then
            current.x[#current.x + 1], current.z[#current.z + 1] = cell[1], cell[2]
         else
            planned[key(cell[1], cell[2])] = nil
            refused += 1
            if #current.x > 0 then
               lines[#lines + 1] = current
            end
            current = { x = {}, z = {}, definition = line.definition, front = line.front }
         end
      end
      if #current.x > 0 then
         lines[#lines + 1] = current
      end
      current = { x = {}, z = {}, definition = line.definition, front = line.front }
   end
   return lines
end

local function enqueue(line: Line)
   for _, part in fitted(line) do
      queue[#queue + 1] = part
   end
end

-- Extra orders for gaps in the fitted front, over its initial budget.
local repair_budget = 0

-- The next line of an arm: from a cell on, while each cell is next to the
-- one before, up to so many cells.
local function arm_line(
   list: { { number } },
   from: number,
   most: number,
   definition: string?
): (Line, number)
   local line: Line = { x = {}, z = {}, definition = definition }
   local to = from
   while to < #list and to - from + 1 < most and adjacent(list[to], list[to + 1]) do
      to += 1
   end
   for i = from, to do
      line.x[#line.x + 1], line.z[#line.z + 1] = list[i][1], list[i][2]
      planned[key(list[i][1], list[i][2])] = { x = list[i][1], z = list[i][2] }
   end
   return line, to
end

-- The front's lines: from the corner out along each arm, a line at a time
-- by turns, until the map's edge, a barrier, or the cells players lay are
-- spent. Ground no wall stands on is stepped over: a patch of it the width
-- of a few cells is slope or rock the enemy walks round, and only a long
-- stretch of it closes the way.
local BARRIER = 24

-- An affordable choke can protect an approach even where the full town
-- perimeter would be too long. Only consider passes on the actual route
-- home, and keep a straight run at the crossing for an own gate.
local CHOKE_LIMIT = 24
local CHOKE_BUDGET_SHARE = 0.3
local choke_only = false
local function plan_choke(length: number)
   local foe = enemy
   local definition = world.index(definition_name)
   if not foe or not definition then
      return
   end
   local spent = 0
   for _, line in queue do
      spent += #line.x
   end
   local budget = math.min(length - spent, math.floor(length * CHOKE_BUDGET_SHARE), LINE_MOST)
   if budget < 5 then
      return
   end
   local home = vec.xz(world.home.x, world.home.z)
   local way = c3.query.route(home, vec.xz(foe.x, foe.z), { waypoints = true })
   if not way.reachable or not way.waypoints then
      return
   end
   local land = world.landmass(world.home)
   local chokes = c3.map.chokes { landmass = land, narrowest = true, limit = CHOKE_LIMIT }
   local candidates: { { index: number, score: number } } = {}
   for index = 1, chokes.count do
      local at, width = chokes:position(index), chokes:width(index)
      local distance = vector.magnitude(home - at)
      if
         width > budget
         or width <= 0
         or distance < 18
         or distance > math.min(140, way.length * 0.55)
      then
         continue
      end
      local crosses = false
      for _, point in way.waypoints do
         if vector.magnitude(point - at) <= c3.map.cell_size then
            crosses = true
         end
      end
      if not crosses then
         continue
      end
      local score = chokes:route(index) / (width * (1 + distance / 80))
      if score > 0 then
         table.insert(candidates, { index = index, score = score })
      end
   end
   table.sort(candidates, function(a, b): boolean
      return a.score > b.score
   end)
   for rank, candidate in candidates do
      if rank > 3 then
         break
      end
      local index = candidate.index
      local a, b = chokes:left(index), chokes:right(index)
      local across = math.abs(a.x - b.x) >= math.abs(a.z - b.z)
      local at = chokes:position(index)
      local span = if across then math.abs(a.x - b.x) else math.abs(a.z - b.z)
      local half = math.max(2, math.ceil(math.max(span, chokes:width(index)) / 2))
      if half * 2 + 1 > budget then
         continue
      end
      local cells: { { number } } = {}
      for step = -half, half do
         local x, z =
            math.floor(at.x) + (if across then step else 0),
            math.floor(at.z) + (if across then 0 else step)
         if planned[key(x, z)] or not wall_ground({ x = x, z = z }, land) then
            break
         end
         table.insert(cells, { x, z })
      end
      if #cells < half * 2 + 1 then
         continue
      end
      if not c3.query.route(home, at, { known_buildings = true }).reachable then
         continue
      end
      local checks = answers(definition, cells)
      local valid = #checks == #cells
      for _, answer in checks do
         valid = valid and fits(answer)
      end
      if not valid then
         continue
      end
      local line = arm_line(cells, 1, budget, definition_name)
      line.front = "choke"
      table.insert(queue, 1, line)
      table.insert(wishes, {
         x = math.floor(at.x) + 0.5,
         z = math.floor(at.z) + 0.5,
         asked = 0,
         done = false,
         front = "choke",
      })
      choke_only = corner == nil
      c3.report("wall-choke", {
         id = chokes:id(index),
         cells = #line.x,
         route = chokes:route(index),
         standalone = choke_only,
      })
      return
   end
end

-- A low start has nothing to spare for a wall in the peace.
personality.register("early-walls", function(): number
   if opening.name == "thousand" then
      return 0
   end
   for _, rate in PEACE_RATES do
      if opening.peace_minutes >= rate.minutes then
         return rate.share * EARLY_SCALE
      end
   end
   return 0
end)

local function peace_cells(): number
   return math.clamp(
      math.floor(CELLS_A_MINUTE * (opening.peace_minutes - PEACE_UNWALLED)),
      CELLS_LEAST,
      CELLS_MOST
   )
end

local function plan_front(out: number, length: number, definition: string?)
   local home = world.home
   local land = world.landmass(home)
   local at = front_corner()
   at = { x = at.x + sx * out, z = at.z + sz * out }

   -- Each arm runs back past the town's side, away from the enemy.
   local arms = { { dx = -sx, dz = 0 }, { dx = 0, dz = -sz } }
   local map = c3.map
   local cells: { { { number } } } = { {}, {} }
   for arm = 1, 2 do
      local step = arms[arm]
      local off = 0
      for along = (if arm == 1 then 0 else 1), 4096 do
         local point = { x = at.x + step.dx * along, z = at.z + step.dz * along }
         if
            point.x < map.origin.x
            or point.z < map.origin.z
            or point.x >= map.origin.x + map.columns * map.cell_size
            or point.z >= map.origin.z + map.rows * map.cell_size
         then
            break
         end
         if wall_ground(point, land) then
            off = 0
            local list = cells[arm]
            list[#list + 1] = { math.floor(point.x), math.floor(point.z) }
         else
            off += 1
            if off >= BARRIER then
               break
            end
         end
      end
   end
   -- A front that cannot reach a barrier on both sides within the budget
   -- leaves a way around it and exposes the crew while it tries to close.
   if #cells[1] + #cells[2] > length then
      return
   end
   if out == 0 then
      corner = at
      walls.radius = world.distance(home, at)
      repair_budget = math.floor(length / 5)
   end
   local index = { 1, 1 }
   while index[1] <= #cells[1] or index[2] <= #cells[2] do
      for arm = 1, 2 do
         local list, from = cells[arm], index[arm]
         if from > #list then
            continue
         end
         local line, to = arm_line(list, from, LINE_MOST, definition)
         line.front = if out == 0 then "front" else "stone"
         enqueue(line)
         index[arm] = to + 1
      end
   end
   -- The gates: one in each arm, so many cells out from the corner, where
   -- the army's ways out to the enemy cross the front.
   if out ~= 0 then
      return
   end
   for arm = 1, 2 do
      local list = cells[arm]
      if #list > GATE_ALONG + 2 then
         local cell = list[GATE_ALONG]
         wishes[#wishes + 1] =
            { x = cell[1] + 0.5, z = cell[2] + 0.5, asked = 0, done = false, front = "front" }
      end
   end
end

-- After peace, while the town is short of peasants, mending waits and the
-- front keeps a small crew: each hand is a gatherer it is still training
-- for.
local function short(): boolean
   return world.seconds >= peace_end() and lines.short()
end

-- The fewest and the most hands the wall takes, and the seconds one hand
-- takes for a piece.
local function least_hands(): number
   local least = if stoned then STONE_HANDS else HANDS
   return if short() then math.min(least, SHORT_HANDS) else least
end

local function most_hands(): number
   local share = if short() then SHORT_SHARE else CREW_SHARE
   return math.max(least_hands(), math.floor(#world.peasants * share))
end

local function piece_seconds(): number
   local fact = world.fact_of(definition_name)
   return (fact and fact.build_seconds or 0) + STEP_SECONDS
end

-- The pieces still to build: the cells not yet ordered and the sites.
local function work_left(): number
   local left = 0
   for _, line in queue do
      left += #line.x
   end
   local count = c3.own.count(definition_name :: string)
   return left + math.max(0, count.all - count.completed)
end

local function wanted_hands(): number
   local needed = math.ceil(work_left() * piece_seconds() / FINISH_SECONDS)
   return math.clamp(needed, least_hands(), most_hands())
end

-- The crew: the wall's own builders, topped up from the free hands nearest
-- the work, so many at a time; and the hands new to it.
local function crew(
   at: Point,
   most_new: number,
   mending: boolean
): ({ number }, { [number]: boolean })
   local ids: { number } = {}
   local fresh: { [number]: boolean } = {}
   crew_worked = true
   for _, peasant in units.of(TASK, world.peasants) do
      ids[#ids + 1] = peasant.id
   end
   if mending and short() then
      return ids, fresh
   end
   local wanted = wanted_hands()
   if #ids >= wanted then
      return ids, fresh
   end
   local free = workers.available()
   table.sort(free, function(a: Entity, b: Entity): boolean
      return world.distance(a, at) < world.distance(b, at)
   end)
   local added = 0
   for _, hand in free do
      if #ids >= wanted or added >= most_new then
         break
      end
      if hand.can_receive_orders ~= false and units.claim(TASK, "economy", hand.id) then
         added += 1
         ids[#ids + 1] = hand.id
         fresh[hand.id] = true
      end
   end
   return ids, fresh
end

-- Each line goes to a few of the crew by turns, as players name one or two
-- builders a wall: the whole crew on one line builds a piece at a time and
-- walks the front's length between its lines.
local BUILDERS_A_LINE = 2
local turn = 0

-- A step between cells as the line it runs along, either way.
local function course(dx: number, dz: number): string
   if dx < 0 or dx == 0 and dz < 0 then
      dx, dz = -dx, -dz
   end
   return string.format("%d:%d", dx, dz)
end

local function shape(line: Line)
   local count = #line.x
   for at = 1, count do
      local cell: string | false = course(1, 0)
      if count > 1 and at == 1 then
         cell = course(line.x[2] - line.x[1], line.z[2] - line.z[1])
      elseif at > 1 then
         local dx, dz = line.x[at] - line.x[at - 1], line.z[at] - line.z[at - 1]
         cell = course(dx, dz)
         if
            at < count and (line.x[at + 1] - line.x[at] ~= dx or line.z[at + 1] - line.z[at] ~= dz)
         then
            cell = false
         end
      end
      shapes[key(line.x[at], line.z[at])] = cell
   end
end

local function lay(line: Line, why: string): boolean
   local definition = line.definition or definition_name
   if definition == nil then
      return false
   end
   local ids, fresh = crew({ x = line.x[1], z = line.z[1] }, BUILDERS_A_LINE, false)
   if #ids == 0 then
      return false
   end
   front_changes += 1
   -- A hand new to the crew drops what it did: a wall queued behind
   -- gathering, which never ends, was never built. New hands take a line
   -- of their own, so that no old hand's queue is dropped.
   local chosen: { number } = {}
   for _, id in ids do
      if fresh[id] then
         chosen[#chosen + 1] = id
      end
   end
   local replace = #chosen > 0
   if not replace then
      for step = 0, math.min(BUILDERS_A_LINE, #ids) - 1 do
         chosen[#chosen + 1] = ids[(turn + step) % #ids + 1]
      end
      turn += #chosen
   end
   c3.command.construct {
      builder_ids = chosen,
      definition = definition,
      wall = { cells_x = line.x, cells_z = line.z },
      queue = if replace then Enums.OrderQueueMode.Replace else Enums.OrderQueueMode.Append,
   }
   walls.cells += #line.x
   ordered_at = world.seconds
   laid[#laid + 1] = { line = line, at = world.seconds }
   shape(line)
   c3.report(
      "wall",
      { cells = #line.x, builders = #chosen, crew = #ids, x = line.x[1], z = line.z[1], why = why }
   )
   return true
end

local function gate_up(front: string): boolean
   for _, wish in wishes do
      if wish.done and wish.front == front then
         return true
      end
   end
   return false
end

-- A front's last line, while no gate of the front stands, gives its cell
-- farthest from the front's wished gates to a line of its own laid last.
local function hold_closing(index: number)
   local line = queue[index]
   local front = line.front :: string
   local best, far = nil, -1
   for at = 1, #line.x do
      local cell = { x = line.x[at] + 0.5, z = line.z[at] + 0.5 }
      local least = math.huge
      for _, wish in wishes do
         if wish.front == front then
            least = math.min(least, world.distance(wish, cell))
         end
      end
      -- An end of the line only when no cell inside it is clear; of equals
      -- the later, so the line's longer part goes first.
      local inner = at > 1 and at < #line.x
      local score = if least < CLOSING_CLEAR then -1 elseif inner then least + 1e6 else least
      if score >= far then
         best, far = at, score
      end
   end
   if best == nil or far < 0 then
      line.closing = true
      return
   end
   local parts: { Line } = {}
   local before: Line = { x = {}, z = {}, definition = line.definition, front = front }
   local after: Line = { x = {}, z = {}, definition = line.definition, front = front }
   for at = 1, #line.x do
      local part = if at < best then before elseif at > best then after else nil
      if part then
         part.x[#part.x + 1], part.z[#part.z + 1] = line.x[at], line.z[at]
      end
   end
   for _, part in { before, after } do
      if #part.x > 0 then
         parts[#parts + 1] = part
      end
   end
   table.remove(queue, index)
   for offset, part in parts do
      table.insert(queue, index + offset - 1, part)
   end
   queue[#queue + 1] = {
      x = { line.x[best] },
      z = { line.z[best] },
      definition = line.definition,
      front = front,
      closing = true,
   }
end

-- Whether a cell waits to close its front: mending a breach beside it lays
-- no gateless front shut.
local function closing_cell(x: number, z: number): boolean
   for _, line in queue do
      if line.closing then
         for at = 1, #line.x do
            if line.x[at] == x and line.z[at] == z then
               return true
            end
         end
      end
   end
   return false
end

-- The queued line to lay next: none while only closing cells wait for
-- their fronts' gates.
local function next_line(): number?
   local index = 1
   while index <= #queue do
      local line = queue[index]
      local front = line.front
      if front == nil or gate_up(front) then
         return index
      end
      if line.closing then
         index += 1
         continue
      end
      local last = true
      for other = index + 1, #queue do
         if queue[other].front == front then
            last = false
            break
         end
      end
      if not last then
         return index
      end
      -- Split, the line's place holds its open parts, or nothing.
      hold_closing(index)
   end
   return nil
end

local function off_centre(from: Point, toward: Point): Point
   local far = math.max(1e-6, world.distance(from, toward))
   return world.ground {
      x = from.x + (toward.x - from.x) / far * OFF_CENTRE,
      z = from.z + (toward.z - from.z) / far * OFF_CENTRE,
   }
end

-- Where the enemy's way to the town crosses an arm of the front; and
-- whether the way is open at all.
local function crossing(): (Point?, boolean)
   local target = enemy :: Point
   local at = corner :: Point
   local home = world.home
   local from, to = off_centre(target, home), off_centre(home, target)
   local route = c3.query.route(
      vec.xz(from.x, from.z),
      vec.xz(to.x, to.z),
      { known_buildings = true, waypoints = true }
   )
   if not route.reachable then
      return nil, false
   end
   local points: { Point } = { from }
   local waypoints: { vector } = route.waypoints or {}
   for _, point in waypoints do
      points[#points + 1] = { x = point.x, z = point.z }
   end
   points[#points + 1] = to
   for index = 2, #points do
      local a, b = points[index - 1], points[index]
      if walls.inside(b) and not walls.inside(a) then
         -- The crossing of the leg with the arm it passes: of the corner's
         -- two lines, the one the leg crosses last.
         local t = 0
         if (a.z - at.z) * sz >= 0 and (b.z - at.z) * sz < 0 then
            t = math.max(t, (a.z - at.z) / (a.z - b.z))
         end
         if (a.x - at.x) * sx >= 0 and (b.x - at.x) * sx < 0 then
            t = math.max(t, (a.x - at.x) / (a.x - b.x))
         end
         return { x = a.x + (b.x - a.x) * t, z = a.z + (b.z - a.z) * t }, true
      end
   end
   return nil, true
end

-- Once the front is laid: is the way closed, and if not, its hole in an
-- arm laid again.
local function check(): string
   local at, open = crossing()
   if not open then
      sealed_at = world.seconds
      if not walls.closed then
         walls.closed = true
         c3.report("wall-closed", { cells = walls.cells })
      end
      return "closed"
   end
   if at == nil then
      walls.closed = false
      return "the way goes round the front"
   end
   for _, wish in wishes do
      if wish.host and world.distance(wish, at) <= GATE_GAP then
         -- An open gate is the shortest way and hides any hole behind it:
         -- the way is asked again with the gates shut now and then.
         local any_open = false
         for id in walls.gates do
            if opened[id] then
               any_open = true
            end
         end
         if
            any_open
            and asked_changes ~= front_changes
            and world.seconds - math.max(sealed_at, asking_until) >= RESEAL_SECONDS
         then
            asking_until, asked_changes = world.seconds + ASK_SECONDS, front_changes
            return "asking with the gates shut"
         end
         if world.seconds < asking_until then
            return "asking with the gates shut"
         end
         if not walls.closed then
            walls.closed = true
            c3.report("wall-closed", { cells = walls.cells, gate = true })
         end
         return "closed but for a gate"
      end
   end
   walls.closed = false
   if repair_budget <= 0 then
      return "the wall budget is spent"
   end
   local spot = key(math.floor(at.x / 4), math.floor(at.z / 4))
   local tries = patches[spot] or 0
   if tries >= PATCHES_A_SPOT and world.seconds - patched_at[spot] >= PATCH_AGAIN then
      tries = 0
   end
   if tries >= PATCHES_A_SPOT then
      return "a hole that holds"
   end
   -- Units standing in the hole go inside before its cells are asked for.
   local since = world.seconds - (cleared[spot] or -math.huge)
   if since >= CLEAR_AGAIN and clear_hole(at) > 0 then
      cleared[spot] = world.seconds
      return "clearing a hole"
   end
   if since < CLEAR_SECONDS then
      return "clearing a hole"
   end
   patches[spot], patched_at[spot] = tries + 1, world.seconds
   local land = world.landmass(world.home)
   local front = corner :: Point
   local along_x = math.abs(at.z - front.z) <= math.abs(at.x - front.x)
   -- The way's waypoints are far apart, so its crossing is only near the
   -- hole: the hole is the cells along the arm near it with no piece
   -- standing or begun on or beside the line, or else the crossing itself.
   -- The public map's coarse cells call a shore water where walls stand and
   -- the enemy walks, so the server's placement judges water cells; land
   -- across it is another bank's.
   local covered: { [number]: boolean } = {}
   local rows = c3.own.objects {
      at = vec.xz(at.x, at.z),
      radius = HOLE_SEARCH + DETOUR_DEPTH + 1,
      limit = 512,
   }
   for row = 1, rows.count do
      if not walls.piece(world.name(rows:definition(row))) then
         continue
      end
      local p = rows:position(row)
      local across = if along_x then math.abs(p.z - front.z) else math.abs(p.x - front.x)
      if across <= DETOUR_DEPTH + 1 then
         covered[math.floor(if along_x then p.x else p.z)] = true
      end
   end
   local origin = math.floor(if along_x then at.x else at.z)
   local holes: { number } = {}
   for step = -HOLE_SEARCH, HOLE_SEARCH do
      local along = origin + step
      local point = if along_x
         then { x = along + 0.5, z = front.z }
         else { x = front.x, z = along + 0.5 }
      -- Only the arm's own side of the corner.
      local beyond = if along_x then (point.x - front.x) * sx > 1 else (point.z - front.z) * sz > 1
      if not covered[along] and not beyond and not foreign_ground(point, land) then
         holes[#holes + 1] = along
      end
   end
   if #holes == 0 then
      for step = -PATCH_SIDE, PATCH_SIDE do
         holes[#holes + 1] = origin + step
      end
   end
   c3.report("wall-hole", {
      x = math.round(at.x),
      z = math.round(at.z),
      along_x = along_x,
      holes = #holes,
      from = holes[1],
      to = holes[#holes],
   })
   -- Each run of hole cells, a cell wider each side, is a line of its own.
   local laid_any = false
   local index = 1
   while index <= #holes do
      local last = index
      while last < #holes and holes[last + 1] == holes[last] + 1 do
         last += 1
      end
      local part: Line = { x = {}, z = {} }
      for along = holes[index] - 1, holes[last] + 1 do
         local x, z =
            if along_x then along else math.floor(front.x),
            if along_x then math.floor(front.z) else along
         part.x[#part.x + 1], part.z[#part.z + 1] = x, z
         planned[key(x, z)] = { x = x, z = z }
      end
      local first = #queue + 1
      enqueue(part)
      for queued = first, #queue do
         repair_budget -= #queue[queued].x
      end
      laid_any = laid_any or #queue >= first
      if repair_budget <= 0 then
         break
      end
      index = last + 1
   end
   return if laid_any then "patching a hole" else "no ground across the hole"
end

-- The cells of a line ordered long enough ago with no piece standing or
-- being built on them leave the plan.
local function settle()
   for index = #laid, 1, -1 do
      local entry = laid[index]
      if world.seconds - entry.at < SETTLE_SECONDS then
         continue
      end
      table.remove(laid, index)
      local line = entry.line
      for at = 1, #line.x do
         local x, z = line.x[at], line.z[at]
         local rows = c3.own.objects { at = vec.xz(x + 0.5, z + 0.5), radius = 1.2, limit = 4 }
         local found = false
         for row = 1, rows.count do
            if walls.piece(world.name(rows:definition(row))) then
               found = true
            end
         end
         if not found then
            planned[key(x, z)] = nil
            dropped += 1
         end
      end
   end
end

-- Where the way to a mine of the town's the front cut off crosses an arm:
-- a gate, once the front is closed.
-- The point on the arm a place beyond the front lies across from, at the
-- place's own row or column.
local function across(place: Point): Point
   local front = corner :: Point
   local point: Point = if (place.z - front.z) * sz >= 0
      then { x = place.x, z = front.z }
      else { x = front.x, z = place.z }
   if (point.x - front.x) * sx > 0 then
      point.x = front.x - sx * GATE_ALONG
   end
   if (point.z - front.z) * sz > 0 then
      point.z = front.z - sz * GATE_ALONG
   end
   return point
end

local function ask_gate(point: Point)
   if #wishes >= GATES_MOST then
      return
   end
   -- Every piece round a point in a tower's way refuses the gate: the wish
   -- goes to the nearest laid point of its arm clear of the towers.
   if tower_in_way(point) then
      local at = corner :: Point
      local on_x = math.abs(point.x - at.x) >= math.abs(point.z - at.z)
      local moved: Point? = nil
      for step = 1, TRAFFIC_STRETCH do
         for _, sign in { 1, -1 } do
            local x = if on_x then point.x + sign * step else point.x
            local z = if on_x then point.z else point.z + sign * step
            local candidate = { x = x, z = z }
            local on_arm = if on_x then (x - at.x) * sx < 0 else (z - at.z) * sz < 0
            if
               moved == nil
               and on_arm
               and planned_near(candidate, 1)
               and not tower_in_way(candidate)
            then
               moved = candidate
            end
         end
         if moved then
            break
         end
      end
      if moved == nil then
         return
      end
      point = moved
   end
   for _, other in wishes do
      if world.distance(other, point) < TRAFFIC_STRETCH then
         return
      end
   end
   wishes[#wishes + 1] = { x = point.x, z = point.z, asked = 0, done = false }
end

-- Gates where the town's own traffic crosses the front: the way to a mine
-- beyond it, and stretches many of its peasants work beyond.
local function wish_gates()
   if not walls.closed then
      return
   end
   local home = world.home
   local from = vec.xz(home.x, home.z)
   for _, role in { world.ROLE.gold_mine, world.ROLE.iron_mine, world.ROLE.coal_mine } do
      for _, mine in world.standing(role) do
         if walls.inside(mine) then
            continue
         end
         if c3.query.route(from, vec.xz(mine.x, mine.z), { known_buildings = true }).reachable then
            continue
         end
         ask_gate(across(mine))
      end
   end
   local stretches: { [string]: { count: number, point: Point } } = {}
   for _, peasant in world.peasants do
      if walls.inside(peasant) then
         continue
      end
      local point = across(peasant)
      local key = math.floor(point.x / TRAFFIC_STRETCH)
         .. ":"
         .. math.floor(point.z / TRAFFIC_STRETCH)
      local stretch = stretches[key]
      if stretch == nil then
         stretches[key] = { count = 1, point = point }
      else
         stretch.count += 1
      end
   end
   for _, stretch in stretches do
      if stretch.count >= TRAFFIC_HANDS then
         ask_gate(stretch.point)
      end
   end
end

local function gate_running(host: number): boolean
   local menu = c3.own.menu(host)
   if menu == nil then
      return false
   end
   for _, option in menu.research do
      if option and option.effect == Enums.UpgradeEffectType.BuildGate and option.running then
         return true
      end
   end
   return false
end

-- Whether the server takes a gate on a piece: the piece finished and laid
-- straight, and within the gate's neighbour reach only two more walls,
-- finished pieces of its kind laid along its line on either side of it. The
-- menu offers the gate on any piece, and a refused piece is not asked again.
local function gate_fits(rows: OwnRows, index: number): boolean
   if rows:progress(index) >= 0 then
      return false
   end
   local name = rows:definition(index)
   local at = vec.flat(rows:position(index))
   local x, z = math.floor(at.x), math.floor(at.z)
   local line = shapes[key(x, z)]
   if not line then
      return false
   end
   local reach = c3.data.rules.gate_neighbor_radius
   -- Soldiers sheltering at the wall share the reach with its pieces.
   local near = c3.own.objects { at = at, radius = reach, nearest = true, limit = 64 }
   local count = 0
   for other = 1, near.count do
      local position = vec.flat(near:position(other))
      if vec.dist(position, at) >= reach or not walls.piece(world.name(near:definition(other))) then
         continue
      end
      local ox, oz = math.floor(position.x), math.floor(position.z)
      if
         near:definition(other) ~= name
         or near:progress(other) >= 0
         or shapes[key(ox, oz)] ~= line
      then
         return false
      end
      if ox ~= x or oz ~= z then
         if course(ox - x, oz - z) ~= line then
            return false
         end
      end
      count += 1
   end
   return count == 3
end

-- The gate research on the own straight piece nearest a wished gate; once
-- the piece is gone, what stands in its place is the gate.
local function raise_gate(wish: Wish)
   local host = wish.host
   if host then
      -- A gate is a wall object under another name than the wall's pieces.
      local rows = c3.own.objects { at = vec.xz(wish.x, wish.z), radius = 2.5, limit = 8 }
      for index = 1, rows.count do
         local name = world.name(rows:definition(index))
         local kind = usage_of(name)
         if name ~= definition_name and (kind == Usage.WeakWall or kind == Usage.HardWall) then
            gate_names[name] = true
            wish.done = true
            c3.report("wall-gate-up", { gate = rows:id(index), definition = name })
            return
         end
      end
      local waited_for = world.seconds - wish.asked
      if waited_for >= GATE_WAIT or waited_for >= GATE_REFUSED and not gate_running(host) then
         local refused = wish.refused or {}
         refused[host] = true
         wish.refused, wish.host = refused, nil
         c3.report("wall-gate-refused", { host = host, waited = math.round(waited_for) })
      end
      return
   end
   -- The wish moves to each piece asked; pieces are looked for round
   -- where it was first wished, or refusals walk it to the corner.
   local origin = wish.origin or { x = wish.x, z = wish.z }
   wish.origin = origin
   local rows = c3.own.objects {
      at = vec.xz(origin.x, origin.z),
      radius = GATE_REACH,
      nearest = true,
      limit = 32,
   }
   for index = 1, rows.count do
      local id = rows:id(index)
      local at = rows:position(index)
      if
         world.name(rows:definition(index)) ~= definition_name
         or wish.refused and wish.refused[id]
         or tower_in_way { x = at.x, z = at.z }
         or not gate_fits(rows, index)
      then
         continue
      end
      local menu = c3.own.menu(id)
      if menu == nil then
         continue
      end
      for _, option in menu.research do
         if
            option
            and option.research
            and option.effect == Enums.UpgradeEffectType.BuildGate
            and option.access == Enums.EconomyBlockReason.None
            and not option.running
         then
            c3.command.research { host_id = id, research = option.research }
            wish.host, wish.x, wish.z, wish.asked = id, at.x, at.z, world.seconds
            wish.waiting = nil
            c3.report("wall-gate", {
               host = id,
               research = option.research,
               seconds = option.seconds,
               x = math.round(at.x),
               z = math.round(at.z),
            })
            return
         end
      end
   end
   -- No piece takes a gate yet: the wish waits, and says so now and then.
   wish.waiting = wish.waiting or world.seconds
   if world.seconds - (wish.waiting :: number) >= GATE_WAIT then
      wish.waiting = world.seconds
      c3.report("wall-gate-waits", { x = math.round(wish.x), z = math.round(wish.z) })
   end
end

-- Hostile land soldiers the team sees within a reach of a point, and a gun
-- or grenadier among them.
local function hostile_near(point: Point, reach: number): (number, Entity?)
   local count, breacher = 0, nil
   for _, cell in grid.near(world.troops, point.x, point.z, reach) do
      for _, entity in cell.items do
         if world.distance(entity, point) > reach then
            continue
         end
         local fact = world.fact(entity)
         local kind = fact and fact.usage
         if kind == nil or kind == Usage.Peasant then
            continue
         end
         count += 1
         if
            kind == Usage.Cannon
            or kind == Usage.Mortar
            or kind == Usage.Grenadier
            or kind == Usage.MultiBarrelCannon
            or kind == Usage.SuperMortar
         then
            breacher = entity
         end
      end
   end
   return count, breacher
end

-- Gates open for the town's own and shut when enemies come near.
local function keep_gates()
   if world.seconds - gates_at < 2 then
      return
   end
   gates_at = world.seconds
   for _, wish in wishes do
      if not wish.done or wish.host == nil then
         continue
      end
      local rows = c3.own.objects { at = vec.xz(wish.x, wish.z), radius = 2, limit = 8 }
      for index = 1, rows.count do
         if is_gate(world.name(rows:definition(index))) then
            local at = rows:position(index)
            walls.gates[rows:id(index)] = { x = at.x, z = at.z }
         end
      end
   end
   for id, at in walls.gates do
      if world.own_by_id(id) == nil then
         walls.gates[id], opened[id], shut[id] = nil, nil, nil
         continue
      end
      -- Shut while an enemy soldier is near, open for sorties and returns
      -- once the way has stayed clear.
      local danger = hostile_near(at, GATE_DANGER)
      local gate = shut[id] or switch.new()
      shut[id] = gate
      switch.step(gate, danger > 0, danger == 0, GATE)
      local open = not gate.on and world.seconds >= asking_until
      if opened[id] ~= open then
         c3.command.production {
            host_id = id,
            kind = if open
               then Enums.ProductionCommandKind.OpenGate
               else Enums.ProductionCommandKind.CloseGate,
         }
         opened[id] = open
         c3.report("wall-gate-state", { gate = id, open = open, enemies = danger })
      end
   end
end

-- Pieces lost leave a breach, mended once no enemy stands near it; pieces
-- hit are repaired by the crew.
local function mend()
   local events = world.events
   if events then
      for index = 1, events.count do
         if
            events:kind(index) == Enums.BotEventKind.Died
            and events:slot(index) == c3.seat.slot
            and walls.piece(world.name(events:definition(index)))
         then
            local at = events:position(index)
            -- The pieces a gate replaces are no breach.
            local gate = false
            for _, wish in wishes do
               if wish.host and world.distance(wish, { x = at.x, z = at.z }) <= 3 then
                  gate = true
               end
            end
            if gate then
               continue
            end
            breaches[#breaches + 1] = { x = at.x, z = at.z, at = world.seconds }
            front_changes += 1
            breached += 1
            c3.report("wall-breach", { x = math.round(at.x), z = math.round(at.z) })
         end
      end
   end
   for index = #breaches, 1, -1 do
      local breach = breaches[index]
      if hostile_near(breach, MEND_CLEAR) > 0 then
         continue
      end
      table.remove(breaches, index)
      local line: Line = { x = {}, z = {} }
      for _, cell in planned do
         if world.distance(cell, breach) <= 2.5 and not closing_cell(cell.x, cell.z) then
            line.x[#line.x + 1], line.z[#line.z + 1] = cell.x, cell.z
         end
      end
      if #line.x == 0 then
         continue
      end
      -- One cell at a time: the cells round a breach need not be a line.
      for at = 1, #line.x do
         lay({ x = { line.x[at] }, z = { line.z[at] } }, "breach")
      end
      mended += 1
      c3.report("wall-mend", { after = math.round(world.seconds - breach.at), cells = #line.x })
   end
   local changed = c3.own.objects {
      changed = last_tick,
      at = vec.xz(world.home.x, world.home.z),
      radius = walls.radius + 30,
      limit = 256,
   }
   last_tick = c3.turn().tick
   for index = 1, changed.count do
      -- A site is short of health too: its line's builders finish it, and
      -- an order for each site pulled the whole crew from piece to piece.
      local progress = changed:progress(index)
      if
         changed:health(index) >= changed:maximum_health(index) or progress >= 0 and progress < 1
      then
         continue
      end
      local name = world.name(changed:definition(index))
      if usage_of(name) ~= usage then
         continue
      end
      local at = changed:position(index)
      if hostile_near({ x = at.x, z = at.z }, MEND_CLEAR) > 0 then
         continue
      end
      local ids, fresh = crew({ x = at.x, z = at.z }, BUILDERS_A_LINE, true)
      local new: { number } = {}
      for id in fresh do
         new[#new + 1] = id
      end
      if #new > 0 then
         c3.command.construct {
            builder_ids = new,
            definition = name,
            existing_id = changed:id(index),
            queue = Enums.OrderQueueMode.Replace,
         }
      elseif #ids > 0 then
         c3.command.construct {
            builder_ids = ids,
            definition = name,
            existing_id = changed:id(index),
            queue = Enums.OrderQueueMode.Append,
         }
      end
   end
end

-- The front's sites no hand builds: a hand that died or was taken left its
-- line's sites, and nobody else had them in a queue. The crew's idle hands,
-- and new ones while it is smaller than the work left needs, take the
-- nearest of them, as many new hands as the sites need and no more: a hand
-- claimed with no site kept gathering, and a line queued behind that was
-- never built. A site with an enemy near waits, as a breach does, and one
-- ordered too often is left; the crew does not wait for either.
local idle_hands = 0
local finished_at = -math.huge
local site_orders: { [number]: { count: number, progress: number, hand: number } } = {}
-- The unfinished sites the crew does not wait for.
local skipped_sites = 0
local function finish()
   if world.seconds - finished_at < FINISH_EVERY then
      return
   end
   finished_at = world.seconds
   local home = world.home
   local reach = 0
   for _, cell in planned do
      reach = math.max(reach, world.distance(home, cell))
   end
   local sites = c3.own.objects {
      definition = c3.data.definitions[definition_name :: string].index,
      at = vec.xz(home.x, home.z),
      radius = reach + 2,
      limit = 1024,
   }
   local idle: { Entity } = {}
   local taken: { [number]: boolean } = {}
   local alive: { [number]: boolean } = {}
   for _, peasant in world.peasants do
      alive[peasant.id] = true
   end
   for _, peasant in units.of(TASK, world.peasants) do
      if peasant.order then
         taken[peasant.order.target_id] = true
      elseif peasant.can_receive_orders ~= false then
         idle[#idle + 1] = peasant
      end
   end
   local open: { { id: number, x: number, z: number, progress: number } } = {}
   skipped_sites = 0
   for row = 1, sites.count do
      local progress = sites:progress(row)
      local id = sites:id(row)
      if progress < 0 or progress >= 1 or taken[id] then
         continue
      end
      local at = sites:position(row)
      local point = { x = at.x, z = at.z }
      local ordered = site_orders[id]
      if ordered and progress > ordered.progress then
         ordered.count, ordered.progress = 0, progress
      end
      if ordered and ordered.count >= SITE_ORDERS or hostile_near(point, MEND_CLEAR) > 0 then
         skipped_sites += 1
         continue
      end
      open[#open + 1] = { id = id, x = at.x, z = at.z, progress = progress }
   end
   idle_hands = #idle
   if #open == 0 then
      return
   end
   local short_of = math.ceil(#open / SITES_A_HAND) - #idle
   if short_of > 0 then
      local _, fresh = crew(open[1], short_of, false)
      for _, peasant in world.peasants do
         if fresh[peasant.id] then
            idle[#idle + 1] = peasant
         end
      end
   end
   crew_worked = true
   for _, peasant in idle do
      local id = peasant.id
      local from: Point = peasant
      for step = 1, SITES_A_HAND do
         local best, far = 0, math.huge
         for at, site in open do
            local distance = world.distance(from, site)
            if distance < far then
               best, far = at, distance
            end
         end
         if best == 0 then
            break
         end
         local site =
            table.remove(open, best) :: { id: number, x: number, z: number, progress: number }
         local ordered = site_orders[site.id]
         if ordered == nil then
            site_orders[site.id] = { count = 0, progress = site.progress, hand = id }
         else
            ordered.count += if alive[ordered.hand] then 1 else 0
            ordered.hand = id
         end
         c3.command.construct {
            builder_ids = { id },
            definition = definition_name :: string,
            existing_id = site.id,
            queue = if step == 1 then Enums.OrderQueueMode.Replace else Enums.OrderQueueMode.Append,
         }
         from = site
      end
   end
end

local function report(now: number)
   if math.floor(now / 60) == math.floor((now - world.turn_seconds) / 60) then
      return
   end
   local count = c3.own.count(definition_name :: string)
   local inside = 0
   for _, entity in world.hostile do
      local found = c3.data.definitions[entity.definition]
      if entity.visible and found and not found.object.building and walls.inside(entity) then
         inside += 1
      end
   end
   local gates, open = 0, 0
   for id in walls.gates do
      gates += 1
      if opened[id] then
         open += 1
      end
   end
   local left = 0
   for _, line in queue do
      left += #line.x
   end
   c3.report("wall-state", {
      ordered = walls.cells,
      standing = count.completed,
      all = count.all,
      left = left,
      dropped = dropped,
      refused = refused,
      closed = walls.closed,
      gates = gates,
      open = open,
      inside = inside,
      breached = breached,
      mended = mended,
      crew = #units.of(TASK, world.peasants),
      wanted = wanted_hands(),
      idle = idle_hands,
      waiting = waited,
   })
end

function walls.think()
   if opening.apart then
      return
   end
   local ends = peace_end()
   local now = world.seconds
   local early = personality.on "early-walls"
   if now < (if early then ends * START_SHARE else ends + LATE_AFTER) then
      return
   end
   if not started then
      if #world.enemy_starts == 0 then
         return
      end
      usage = Usage.WeakWall
      definition_name = find_definition(Usage.WeakWall)
      if not early and opening.name == "millions" then
         local stone = find_definition(Usage.HardWall)
         if stone then
            usage, definition_name, stoned = Usage.HardWall, stone, true
         end
      end
      local initial_length = if early then peace_cells() else LATE_CELLS
      if definition_name and most_hands() * START_SECONDS < initial_length * piece_seconds() then
         if waited ~= "the town cannot spare a crew" then
            waited = "the town cannot spare a crew"
            c3.report("wall-waits", { hands = most_hands(), peasants = #world.peasants })
         end
         return
      end
      started = true
      local home = world.home
      local land = world.landmass(home)
      local least = math.huge
      for _, start in world.enemy_starts do
         local far = world.distance(home, start)
         if world.landmass(start) == land and far < least then
            enemy, least = start, far
         end
      end
      if definition_name and enemy then
         plan_front(0, initial_length, nil)
         plan_choke(initial_length)
      end
      c3.report("wall-plan", {
         early = early,
         definition = definition_name or "",
         radius = math.round(walls.radius),
         lines = #queue,
         why = if definition_name == nil
            then "no wall on the menu"
            elseif enemy == nil then "no enemy start on the home land"
            elseif choke_only then "choke"
            elseif corner == nil then "front exceeds the wall budget"
            else "planned",
      })
   end
   if definition_name == nil or enemy == nil or (corner == nil and not choke_only) then
      return
   end
   report(now)
   crew_worked = false
   settle()
   mend()
   finish()
   keep_gates()
   local _, breacher = hostile_near(world.home, walls.radius + BREACHER_REACH)
   walls.breacher = if breacher and not walls.inside(breacher)
      then { x = breacher.x, z = breacher.z }
      else nil
   if now >= ends - GATE_LEAD then
      wish_gates()
      for _, wish in wishes do
         if not wish.done then
            raise_gate(wish)
         end
      end
   end
   if
      not choke_only
      and not stoned
      and opening.name == "millions"
      and now >= ends + STONE_AFTER
   then
      stoned = true
      local stone = find_definition(Usage.HardWall)
      if stone then
         plan_front(STONE_OUT, math.floor(STONE_SHARE * peace_cells()), stone)
         c3.report("wall-stone", { definition = stone, lines = #queue })
      end
   end
   if now - ordered_at < ORDER_SECONDS then
      switch.step(crew_kept, crew_worked, not crew_worked, CREW)
      return
   end
   local chosen = next_line()
   local line = if chosen then queue[chosen] else nil
   if line and lay(line, if line.closing then "a gate stands" else "the front") then
      table.remove(queue, chosen :: number)
   end
   switch.step(crew_kept, crew_worked, not crew_worked, CREW)
   if line then
      return
   end
   -- The front laid out: once its last line had time to stand, the way is
   -- asked for and its holes closed. The crew goes back to the town once
   -- every piece is finished and it had nothing to lay for a while, the way
   -- closed or not: a site stops the enemy's way but any soldier takes it,
   -- and a crew kept for a hole no patch holds stood idle all game. While
   -- closing cells wait for a gate the front is open and the crew has
   -- nothing to lay.
   local gateless = #queue > 0
   if gateless then
      waited = "the closing cell waits for a gate"
   elseif not choke_only and #laid == 0 then
      waited = check()
   end
   local count = c3.own.count(definition_name :: string)
   if now >= ends and count.completed + skipped_sites >= count.all and not crew_kept.on then
      units.release_all(TASK)
   end
end

return walls
