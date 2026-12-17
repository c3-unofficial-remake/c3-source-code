--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- One force as one body: it gathers, marches in its formation, engages,
-- falls back when the fight turns, regroups and goes on. war/forces gives
-- it its members and its goal; this decides how it gets there. Each state
-- has its reason, which the force reports when it changes.
local Enums = require "@lib/enums"
local vec = require "@lib/vec"
local world = require "@pkg/world"
type Point = world.Point
type Entity = world.Entity
local intel = require "@pkg/war/intel"
local units = require "@pkg/units"
local picture = require "@pkg/war/picture"
local sight = require "@pkg/war/sight"
local layout = require "@pkg/war/layout"
local capture = require "@pkg/war/capture"
local strategy = require "@pkg/war/strategy"
local scars = require "@pkg/war/scars"
local switch = require "@pkg/switch"
type Part = layout.Part
type Switch = switch.Switch

export type Job =
   "guard"
   | "main"
   | "reserve"
   | "riders"
   | "scouts"
   | "landing"
   | "garrison"
   | "transit"
export type State = "gather" | "hold" | "march" | "engage" | "retreat" | "regroup"
-- What a force is sent to do: stand at a point, or fight at one. leash:
-- how far from home it may follow a fight; target: a building to bring
-- down there; disengage: it walks there straight and takes no fight on the
-- way, out of fire it must not stand in.
export type Goal = {
   kind: "hold" | "attack",
   key: string,
   x: number,
   z: number,
   facing: Point?,
   leash: number?,
   target: number?,
   why: string,
   disengage: boolean?,
}
export type Force = {
   id: number,
   job: Job,
   state: State,
   since: number,
   why: string,
   goal: Goal?,
   rally: Point,
   -- Squads by id and loose units by id; members of this think.
   squads: { [number]: boolean },
   loose: { [number]: boolean },
   units: { Entity },
   parts: { Part },
   -- Its body's middle (the median of its units), their mean distance from
   -- it and the distance nine in ten of them are within.
   center: Point,
   spread: number,
   p90: number,
   strength: number,
   count: number,
   -- The goal it has gathered short of before going in.
   staged: string?,
   -- The strength it had when its fight began, and the enemy then.
   engaged_with: number,
   -- The last formation it was ordered to, and where each part was sent
   -- by its key.
   ordered: { x: number, z: number, fx: number, fz: number, attack: boolean, at: number }?,
   sent: { [number]: { x: number, z: number, attack: boolean } },
   route: { goal: string, x: number, z: number, points: { Point } }?,
   -- The block's anchor as last ordered, and when a march last moved it on.
   anchor: Point?,
   advanced: number,
   -- Where its one wave of attack-moves went in, for the rest of the fight.
   wave: { x: number, z: number, fx: number, fz: number }?,
   -- When the main army's formed charge was last aimed.
   charged: number,
   -- When it last set out at an enemy target, and last attacked its building.
   launched: number,
   struck: number,
   -- The move orders it gave its parts while fighting, and the parts it fought with, summed over its thinks.
   receipt: { unit: number, command: number }?,
   fight_moves: number,
   fight_parts: number,
   -- Whether it is held back after falling back (riders that met
   -- soldiers, a force outnumbered off its own ground, a fight it was
   -- losing): from where, how far round it the enemy is weighed, and the
   -- share of its strength the enemy there must fall under to let it out.
   held_back: Switch,
   -- The middle of the enemy soldiers round the force at its last two
   -- thinks, for whether they come at it (force.soldiers_coming).
   soldiers_seen: { think: number, at: number, middle: Point?, closing: number, missed: number },
   back_from: Point?,
   back_reach: number,
   back_odds: number,
   -- The enemy soldier the force goes at while the enemies round it stand
   -- across water from it (force.act).
   quarry: number?,
}

local force = {
   -- Whether known enemy guns or towers reach a point (war/fire sets it:
   -- it needs this module, so this one cannot need it).
   in_fire = function(_point: Point): boolean
      return false
   end,
   -- State changes of every force over the match.
   changes = 0,
}

-- A force is gathered when this share of it stands this near its anchor;
-- it waits no longer than so many seconds. It marches a step this long at
-- a time and waits for the slow when its spread grows past this. It
-- engages within this reach of its goal or of an enemy, gives up a fight
-- when it has lost this share and its odds there are under these, and
-- regroups for so many seconds.
local GATHERED = 0.6
local GATHER_RADIUS = 30
local GATHER_SECONDS = 45
local STEP = 45
local STRUNG = 40
-- A marching force gathers this far short of an enemy target before going
-- in, and waits there no longer than so many seconds.
-- A marching block's anchor moves on this far at a time, once no part is
-- further than LAG from its slot, or after so many seconds.
local ADVANCE = 15
local LAG = 15
-- A body's middle and spread are measured on at most this many of its members.
local SAMPLE = 256
-- A route is made again once its goal moved this far. One that crosses
-- ground scarred as deep as a gathering point keeps off, across the width
-- a scar reads at, is weighed against ways round, through a point this far
-- to either side of the way's middle; not when the scars lie at its end,
-- where no way round leads.
local ROUTE_SHIFT = 20
local ROUTE_SCARRED = scars.SCARRED * scars.WIDTH
local DETOUR = 60
-- A formed charge is aimed again at the enemy mass this often.
local personality = require "@pkg/strategy/personality"
local CHARGE_AIM_SECONDS = 20
local CATCH_UP_SECONDS = 20
local STAGE = 45
local STAGE_SECONDS = 60
-- The block a force stands in reaches this far for the root of its count.
local BODY_A_MAN = 2.2
local ENGAGE_REACH = 35
local RETREAT_LOSS = 0.6
local RETREAT_ODDS = 0.8
-- A force that fell back stays back at least so long, and until the enemy
-- groups it fell back from, as the team remembers them there at their
-- full strength, are under its own strength times these, or so long has
-- passed: the odds that sent it back, met once more on the way out to the
-- same goal, sent it back again and again. A group seen gone or weaker
-- lets it out; one out of sight does not until it is forgotten.
local FELL_BACK_SECONDS = 45
local FELL_BACK_MOST = 300
local MOUNTED_RETRY = 75
-- The enemy it fell back from is weighed this much wider round the place
-- than it was met: met at the edge of the reach, it stood half outside it.
local FELL_BACK_WIDER = 1.5
local LOSING_CLEAR = 1
local OUTNUMBERED_CLEAR = 1
local FLEE_CLEAR = 0.5
local FELL_BACK: switch.Timing = { least_on = FELL_BACK_SECONDS }
-- Off own ground a force turns back from enemy this many times its strength
-- there before it is drawn into a fight.
local AVOID_ODDS = 1.3
-- The keys of loose foot's blocks start here, past every squad's.
local LOOSE_KEY = 1e9
-- Riders and scouts turn back from enemy soldiers this strong beside their own.
local FLEE_ODDS = 0.6
local REGROUP_SECONDS = 20
local ARRIVED = 12
-- Two anchors this near are one; an order is renewed after so many
-- seconds while the force has not reached it.
local BAND = 5
-- A part whose place moved less than this keeps its order; one standing
-- idle further than this from its place is sent back to it.
local SLOT_SLACK = 6
local STRAYED = 25
local RENEW_SECONDS = 25
local ENGAGE_RENEW_SECONDS = 30
local ENGAGE_BAND = 35
-- Under these odds over the enemy near (on own ground, against raiders
-- among the peasants, the lower) a force off its own ground stands off.
local CHARGE_ODDS = 1.4
local HOME_CHARGE_ODDS = 0.8
-- How long a force stands off its own ground facing an enemy it cannot
-- charge before it steps back.
local STANDOFF_SECONDS = 45
-- Seconds between two attack orders at a building.
local STRIKE_SECONDS = 20
-- Loose foot moves in blocks of this many.
local BLOCK = 36

function force.new(id: number, job: Job, rally: Point): Force
   return {
      id = id,
      job = job,
      state = "hold",
      since = world.seconds,
      why = "new",
      goal = nil,
      rally = rally,
      squads = {},
      loose = {},
      units = {},
      parts = {},
      center = rally,
      spread = 0,
      p90 = 0,
      strength = 0,
      count = 0,
      staged = nil,
      engaged_with = 0,
      ordered = nil,
      sent = {},
      route = nil,
      anchor = nil,
      advanced = -math.huge,
      wave = nil,
      charged = -math.huge,
      launched = -math.huge,
      struck = -math.huge,
      fight_moves = 0,
      fight_parts = 0,
      held_back = switch.new(),
      soldiers_seen = { think = -math.huge, at = -math.huge, middle = nil, closing = 0, missed = 0 },
      back_from = nil,
      back_reach = 0,
      back_odds = 0,
      quarry = nil,
   }
end

-- Keep one witness per force. A later order may replace this one before
-- the next observation, so only a matching own row proves admission.
function force.ordered(f: Force, unit: number, command: number)
   f.receipt = { unit = unit, command = command }
   if f.state == "engage" then
      f.fight_moves += 1
   end
end

local function set(f: Force, state: State, why: string)
   if f.state == state and f.why == why then
      return
   end
   if state ~= "engage" then
      f.wave, f.charged = nil, -math.huge
   end
   if state ~= f.state then
      force.changes += 1
   end
   f.state, f.since, f.why = state, world.seconds, why
   local goal = f.goal
   c3.report("force", {
      id = f.id,
      job = f.job,
      state = state,
      why = why,
      x = f.center.x,
      z = f.center.z,
      units = f.count,
      strength = f.strength,
      goal = if goal then goal.key else "",
      gx = if goal then goal.x else 0,
      gz = if goal then goal.z else 0,
   })
end

-- The k-th smallest of a list (1-based), reordering it: a partial
-- selection, not a sort.
local function select(values: { number }, k: number): number
   local low, high = 1, #values
   while low < high do
      local pivot = values[(low + high) // 2]
      local i, j = low, high
      while i <= j do
         while values[i] < pivot do
            i += 1
         end
         while values[j] > pivot do
            j -= 1
         end
         if i <= j then
            values[i], values[j] = values[j], values[i]
            i += 1
            j -= 1
         end
      end
      if k <= j then
         high = j
      elseif k >= i then
         low = i
      else
         return values[k]
      end
   end
   return values[k]
end

-- Each definition's arm in a force, and whether it shoots: a force of
-- thousands is sorted into its arms every think.
type Arm = { arm: "guns" | "horse" | "shot" | "line", ranged: boolean, force: number }
local arms: { [string]: Arm } = {}
local function arm_of(unit: Entity): Arm
   local known = arms[unit.definition]
   if known then
      return known
   end
   local fact = world.fact(unit)
   local ranged = fact ~= nil and fact.attack_range >= 8
   local arm: "guns" | "horse" | "shot" | "line" = if fact and fact.artillery
      then "guns"
      elseif fact and fact.mounted then "horse"
      elseif ranged then "shot"
      else "line"
   local made: Arm = { arm = arm, ranged = ranged, force = intel.force(unit) }
   if fact then
      arms[unit.definition] = made
   end
   return made
end

-- A force's parts, middle, spread and strength from its members of this think.
local function build(f: Force, list: { Entity }, taken: { [number]: boolean })
   local by_squad: { [number]: { Entity } } = {}
   for _, unit in list do
      local squad = unit.squad_id
      if squad ~= 0 and f.squads[squad] then
         local members = by_squad[squad] or {}
         by_squad[squad] = members
         members[#members + 1] = unit
      end
   end
   -- A squad gone, or one another task took a member of (a detachment), is
   -- no longer the force's.
   for squad in f.squads do
      if not by_squad[squad] or taken[squad] then
         f.squads[squad] = nil
         by_squad[squad] = nil
      end
   end
   -- A loose soldier another task took (a post) is no longer the force's.
   for id in f.loose do
      local owner = units.owner(id)
      if not world.by_id[id] or (owner ~= nil and owner ~= "force") then
         f.loose[id] = nil
      end
   end
   local members: { Entity } = {}
   local parts: { Part } = {}
   local strength = 0
   local shot_foot: { number }, line_foot: { number }, horse: { number }, guns: { number } =
      {}, {}, {}, {}
   for _, unit in list do
      local squad = unit.squad_id
      local in_squad = squad ~= 0 and by_squad[squad] ~= nil
      if not in_squad and not f.loose[unit.id] then
         continue
      end
      members[#members + 1] = unit
      local kind = arm_of(unit)
      strength += kind.force
      if not in_squad then
         local arm = kind.arm
         if arm == "guns" then
            guns[#guns + 1] = unit.id
         elseif arm == "horse" then
            horse[#horse + 1] = unit.id
         elseif arm == "shot" then
            shot_foot[#shot_foot + 1] = unit.id
         else
            line_foot[#line_foot + 1] = unit.id
         end
      end
   end
   for squad, squad_members in by_squad do
      local ids: { number } = {}
      local ranged = 0
      for _, unit in squad_members do
         ids[#ids + 1] = unit.id
         if arm_of(unit).ranged then
            ranged += 1
         end
      end
      parts[#parts + 1] =
         { ids = ids, size = #ids, arm = if ranged * 2 > #ids then "shot" else "line", key = squad }
   end
   local function blocks(ids: { number }, arm: "line" | "shot")
      table.sort(ids)
      for first = 1, #ids, BLOCK do
         local block = table.move(ids, first, math.min(#ids, first + BLOCK - 1), 1, {})
         -- Loose blocks after the squads, so the squads take the middle.
         parts[#parts + 1] = { ids = block, size = #block, arm = arm, key = LOOSE_KEY + block[1] }
      end
   end
   blocks(line_foot, "line")
   blocks(shot_foot, "shot")
   if #horse > 0 then
      parts[#parts + 1] = { ids = horse, size = #horse, arm = "horse", key = -1 }
   end
   if #guns > 0 then
      parts[#parts + 1] = { ids = guns, size = #guns, arm = "guns", key = -3 }
   end
   -- Where parts that are gone were sent is forgotten.
   local present: { [number]: boolean } = {}
   for _, part in parts do
      present[part.key] = true
   end
   if #horse > 0 then
      present[-2] = true
   end
   for key in f.sent do
      if not present[key] then
         f.sent[key] = nil
      end
   end
   f.units, f.parts, f.count, f.strength = members, parts, #members, strength
   local count = #members
   if count > 0 then
      -- The median, not the mean: stragglers do not drag the body's middle.
      -- A large body is measured on an even sample of its members.
      local stride = math.max(1, count // SAMPLE)
      local xs, zs, sample = {}, {}, {}
      for index = 1, count, stride do
         local unit = members[index]
         xs[#xs + 1], zs[#zs + 1], sample[#sample + 1] = unit.x, unit.z, unit
      end
      local middle = (#xs + 1) // 2
      local center = { x = select(xs, middle), z = select(zs, middle) }
      local distances = table.create(#sample, 0)
      local spread = 0
      for index, unit in sample do
         local far = world.distance(unit, center)
         distances[index] = far
         spread += far
      end
      f.center, f.spread, f.p90 =
         center, spread / #sample, select(distances, math.max(1, math.ceil(#sample * 0.9)))
   else
      f.spread, f.p90 = 0, 0
   end
end

-- Every force's members of this think, from one pass over the soldiers.
function force.observe_all(list: { Force })
   local by_squad: { [number]: Force } = {}
   local by_loose: { [number]: Force } = {}
   local members: { [Force]: { Entity } } = {}
   for _, f in list do
      members[f] = {}
      for squad in f.squads do
         by_squad[squad] = f
      end
      for id in f.loose do
         by_loose[id] = f
      end
   end
   local taken: { [number]: boolean } = {}
   for _, unit in world.soldiers do
      local squad = unit.squad_id
      local f = (squad ~= 0 and by_squad[squad]) or by_loose[unit.id]
      if f == nil then
         continue
      end
      table.insert(members[f], unit)
      if squad ~= 0 and by_squad[squad] then
         local owner = units.owner(unit.id)
         if owner ~= nil and owner ~= "force" then
            taken[squad] = true
         end
      end
   end
   for _, gun in world.guns do
      local f = by_loose[gun.id]
      if f then
         table.insert(members[f], gun)
      end
   end
   for _, f in list do
      build(f, members[f], taken)
   end
end

-- A point kept inside the map: a block's back rows can reach past its edge,
-- and the server refuses a move whose place is off the map.
local function on_map(point: Point): Point
   local map = c3.map
   local margin = map.cell_size
   return {
      x = math.clamp(
         point.x,
         map.origin.x + margin,
         map.origin.x + map.columns * map.cell_size - margin
      ),
      z = math.clamp(
         point.z,
         map.origin.z + margin,
         map.origin.z + map.rows * map.cell_size - margin
      ),
   }
end

-- Orders the force into its formation at an anchor. A squad that stands
-- earns its formation's standing bonus, and any order takes it away: so
-- what was told the same place is not told again, a force that reached its
-- formation is left standing, and a part is sent only when its own place
-- moved or it is new.
local function form(
   f: Force,
   anchor: Point,
   facing: Point,
   attack: boolean,
   renew: number?,
   band: number?
)
   if #f.parts == 0 then
      return
   end
   local was = f.ordered
   local now = world.seconds
   local same = was ~= nil
      and math.abs(was.x - anchor.x) + math.abs(was.z - anchor.z) <= (band or BAND)
      and was.fx * facing.x + was.fz * facing.z > 0.9
      and was.attack == attack
   local stale = was == nil or now - was.at >= (renew or RENEW_SECONDS)
   local only_new = same and (not stale or world.distance(f.center, anchor) <= ARRIVED)
   local land = if f.job == "landing"
         or f.job == "garrison"
         or f.job == "transit"
      then world.landmass(f.rally)
      else nil
   local ground = world.ground(was and only_new and { x = was.x, z = was.z } or anchor, land)
   local heading = if was and only_new then { x = was.fx, z = was.fz } else facing
   local sent = f.sent
   local fighting = f.state == "engage"
   for _, slot in layout.slots(f.parts, ground, heading) do
      local to = world.ground(on_map(slot.to), land)
      local before = sent[slot.key]
      local first = world.by_id[slot.ids[1]]
      local strayed = first ~= nil and first.order == nil and world.distance(first, to) > STRAYED
      -- In a fight a part already sent in is never told again: every new
      -- order breaks off the blows it was striking (26 town fights restored
      -- against Hetman: its soldiers struck 0.75 as often as Hetman's; kill
      -- ratio 0.47 renewing, 0.61 without). A part still on a march's
      -- plain move is sent in: it would walk through the enemy.
      if
         before
         and (
            fighting and before.attack
            or not strayed
               and (only_new or (not stale and before.attack == attack and math.abs(before.x - to.x) + math.abs(
                  before.z - to.z
               ) <= SLOT_SLACK))
         )
      then
         continue
      end
      -- A part sent at the enemy goes with an attack-move, squads too: on a
      -- plain move a squad walks into the enemy and fights only what hits
      -- it (10 games against Hetman: kills 0.70 of Hetman's with plain
      -- moves, 0.90 with attack-moves). A gun cannot take one: the order
      -- is refused whole.
      force.ordered(
         f,
         slot.ids[1],
         c3.command.move {
            unit_ids = slot.ids,
            to = vec.xz(to.x, to.z),
            facing = vec.xz(heading.x, heading.z),
            attack_move = if attack and slot.arm ~= "guns" then true else nil,
         }
      )
      sent[slot.key] = { x = to.x, z = to.z, attack = attack }
   end
   if not only_new then
      f.ordered =
         { x = anchor.x, z = anchor.z, fx = facing.x, fz = facing.z, attack = attack, at = now }
   end
   f.anchor = ground
end

-- Whether a part of the block is further than LAG from the slot it was
-- last sent to: the targets form recorded, not a second layout.
local function behind(f: Force): boolean
   for _, part in f.parts do
      local sent = f.sent[part.key]
      if sent == nil then
         continue
      end
      local x, z, n = 0, 0, 0
      for _, id in part.ids do
         local unit = world.by_id[id]
         if unit then
            x += unit.x
            z += unit.z
            n += 1
         end
      end
      if n > 0 and math.abs(x / n - sent.x) + math.abs(z / n - sent.z) > LAG then
         return true
      end
   end
   return false
end

-- The waypoints of a land route, the engine's danger field weighed in; nil
-- where it does not reach.
local function land_route(from: Point, to: Point): { Point }?
   local found = c3.query.route(
      vec.xz(from.x, from.z),
      vec.xz(to.x, to.z),
      { danger_weight = 0.5, waypoints = true }
   )
   if not found.reachable or not found.waypoints then
      return nil
   end
   local points: { Point } = {}
   for _, point in found.waypoints do
      points[#points + 1] = { x = point.x, z = point.z }
   end
   return points
end

-- The way to a point, round the ground where the town lost men when a way
-- round costs less: the engine's route knows only the fire it sees now,
-- and an army walked back through the guns it had lost men to once they
-- were out of sight.
local function scarred_route(from: Point, to: Point, blocked: Point?): { Point }?
   local points = land_route(from, to)
   if points == nil then
      return nil
   end
   local best, scarred = scars.cost(from, points)
   local across = layout.toward(from, to)
   local middle = { x = (from.x + to.x) / 2, z = (from.z + to.z) / 2 }
   -- A scout can be turned away without casualties. Avoid that stretch
   -- on the next sortie even when there are no scars on the direct road.
   local skirt = false
   if blocked then
      local dx, dz = blocked.x - from.x, blocked.z - from.z
      local along = dx * across.x + dz * across.z
      if
         along > GATHER_RADIUS
         and along < world.distance(from, to)
         and math.abs(dx * across.z - dz * across.x) < ENGAGE_REACH
      then
         middle = blocked
         best += DETOUR * 2
         skirt = true
      end
   end
   if not skirt and (scarred < ROUTE_SCARRED or scars.scarred(to)) then
      return points
   end
   local land = world.landmass(from)
   local chosen = points
   for _, side in { 1, -1 } do
      local via = world.ground(
         { x = middle.x - across.z * DETOUR * side, z = middle.z + across.x * DETOUR * side },
         land
      )
      if world.landmass(via) ~= land then
         continue
      end
      local first = land_route(from, via)
      local second = first and land_route(via, to)
      if first == nil or second == nil then
         continue
      end
      local way = first
      if #way == 0 or world.distance(way[#way], via) > 1 then
         way[#way + 1] = via
      end
      table.move(second, 1, #second, #way + 1, way)
      local cost = scars.cost(from, way)
      if skirt then
         cost += intel.near(via, ENGAGE_REACH)
      end
      if cost < best then
         chosen, best = way, cost
      end
   end
   if chosen ~= points then
      c3.report("scar-detour", {
         from_x = math.round(from.x),
         from_z = math.round(from.z),
         x = math.round(to.x),
         z = math.round(to.z),
         scarred = math.round(scarred),
      })
   end
   return chosen
end

-- The next point on the way to the goal, a step from the force's middle,
-- along a land route that goes round known fire and scarred ground.
local function step_toward(f: Force, goal: Goal, from: Point, step: number): Point
   local target = { x = goal.x, z = goal.z }
   if world.distance(from, target) <= step then
      return target
   end
   local route = f.route
   -- A goal that keeps its key moves with what it follows (a threat, the
   -- defence point): its route is made again once it moved this far.
   if
      route == nil
      or route.goal ~= goal.key
      or math.abs(route.x - target.x) + math.abs(route.z - target.z) > ROUTE_SHIFT
   then
      local made = nil :: { goal: string, x: number, z: number, points: { Point } }?
      -- A goal by the water (a shore to board at) is no land end for a route.
      local land_end = world.ground(target, world.landmass(from))
      local retry = (f.job == "scouts" or f.job == "riders")
         and not force.defending_home(f, goal)
         and world.seconds - f.held_back.since < MOUNTED_RETRY
      local found = scarred_route(from, land_end, if retry then f.back_from else nil)
      local points: { Point } = found or {}
      if found == nil then
         c3.report("no-route", {
            job = f.job,
            goal = goal.key,
            x = math.round(target.x),
            z = math.round(target.z),
            from_x = math.round(from.x),
            from_z = math.round(from.z),
         })
      end
      points[#points + 1] = target
      made = { goal = goal.key, x = target.x, z = target.z, points = points }
      f.route = made
      route = made
   end
   assert(route, "a route was made above")
   -- Drop the waypoints already passed.
   while #route.points > 1 and world.distance(from, route.points[1]) <= step * 0.6 do
      table.remove(route.points, 1)
   end
   local next_point = route.points[1]
   local far = world.distance(from, next_point)
   if far <= step then
      return next_point
   end
   return {
      x = from.x + (next_point.x - from.x) / far * step,
      z = from.z + (next_point.z - from.z) / far * step,
   }
end

-- How far round its anchor a force's block reaches: a large force stands
-- in a larger block.
local function body_radius(f: Force): number
   return math.max(GATHER_RADIUS, BODY_A_MAN * math.sqrt(f.count))
end

local function gathered(f: Force, anchor: Point): boolean
   local near = 0
   local radius = body_radius(f)
   for _, unit in f.units do
      if world.distance(unit, anchor) <= radius then
         near += 1
      end
   end
   return near >= f.count * GATHERED
end

local function facing_of(f: Force, goal: Goal?): Point
   if goal and goal.facing then
      return goal.facing
   end
   if goal then
      return layout.toward(f.center, { x = goal.x, z = goal.z })
   end
   local was = f.ordered
   if was then
      return { x = was.fx, z = was.fz }
   end
   return layout.toward(world.home, f.center)
end

-- Falls back to the rally from where the force stands, held back there
-- until the enemy within the reach of this point is under odds times its
-- strength.
local function fall_back(f: Force, why: string, reach: number, odds: number)
   f.back_from, f.back_reach, f.back_odds = { x = f.center.x, z = f.center.z }, reach, odds
   switch.set(f.held_back, true)
   f.route = nil
   set(f, "retreat", why)
   form(f, f.rally, layout.toward(f.rally, f.center), false)
end

-- How near an enemy soldier stands to one of a force's men to be at it,
-- how fast the middle of the soldiers round it closes on it to be coming
-- at it, for how many thinks in a row (a middle that jumped once as more
-- of them came into sight sent the army charging into the guns' reach),
-- and for how many thinks out of sight the count of them holds.
local CONTACT = 15
local COMING_SPEED = 0.6
local COMING_THINKS = 2
local UNSEEN_THINKS = 1

-- Soldiers by landmass and cell of CONTACT, each cell kept as the box its
-- soldiers stand in and their places: contact is read cell against cell,
-- and soldier against soldier only in cells whose boxes come that near, so
-- thousands on each side of a river cost a pass over each side and no more.
type Box = {
   min_x: number,
   max_x: number,
   min_z: number,
   max_z: number,
   xs: { number },
   zs: { number },
}
type Boxes = { [number]: { [number]: Box } }
type Soldier = { x: number, z: number, land: number }

local function cell_key(column: number, row: number): number
   return (column + 32768) * 65536 + row + 32768
end

local function add_to(boxes: Boxes, land: number, x: number, z: number)
   local by_cell = boxes[land]
   if by_cell == nil then
      by_cell = {}
      boxes[land] = by_cell
   end
   local key = cell_key(math.floor(x / CONTACT), math.floor(z / CONTACT))
   local box = by_cell[key]
   if box == nil then
      by_cell[key] = { min_x = x, max_x = x, min_z = z, max_z = z, xs = { x }, zs = { z } }
   else
      box.min_x, box.max_x = math.min(box.min_x, x), math.max(box.max_x, x)
      box.min_z, box.max_z = math.min(box.min_z, z), math.max(box.max_z, z)
      box.xs[#box.xs + 1] = x
      box.zs[#box.zs + 1] = z
   end
end

-- The enemy soldiers in sight, their guns left out, made once a think from
-- its list of the hostile: their boxes, and each with its landmass.
local soldiers_of: { Entity }? = nil
local enemy_boxes: Boxes = {}
local soldier_list: { Soldier } = {}

local function enemy_soldiers(): (Boxes, { Soldier })
   local hostile = world.hostile
   if soldiers_of == hostile then
      return enemy_boxes, soldier_list
   end
   soldiers_of = hostile
   table.clear(enemy_boxes)
   table.clear(soldier_list)
   for _, entity in hostile do
      local fact = world.fact(entity)
      if
         not entity.visible
         or fact == nil
         or not fact.armed
         or fact.building
         or fact.artillery
         or fact.usage == Enums.ObjectUsage.Peasant
         or fact.medium ~= Enums.ObjectMedium.Land
      then
         continue
      end
      local land = world.landmass(entity)
      soldier_list[#soldier_list + 1] = { x = entity.x, z = entity.z, land = land }
      add_to(enemy_boxes, land, entity.x, entity.z)
   end
   return enemy_boxes, soldier_list
end

-- Whether a soldier of one cell stands within CONTACT of one of the other:
-- boxes near each other can hold no two soldiers that near.
local function near(ours: Box, theirs: Box): boolean
   local reach = CONTACT * CONTACT
   local their_x, their_z = theirs.xs, theirs.zs
   for index, x in ours.xs do
      local z = ours.zs[index]
      for other, tx in their_x do
         local dx, dz = tx - x, their_z[other] - z
         if dx * dx + dz * dz <= reach then
            return true
         end
      end
   end
   return false
end

-- Each force's contact of this think, for the several asking.
local contacts: { [Force]: { units: { Entity }, hostile: { Entity }, result: boolean } } = setmetatable(
   {},
   { __mode = "k" }
) :: any

-- Whether enemy soldiers on its landmass stand within CONTACT of the
-- force's men, cell of its men against the cells of theirs round it:
-- measured round the force's middle, soldiers fighting its forward troops,
-- or its front while a calm column stood behind them, were not at it.
local function in_contact(f: Force): boolean
   local theirs, list = enemy_soldiers()
   local known = contacts[f]
   if known and known.units == f.units and known.hostile == world.hostile then
      return known.result
   end
   local result = false
   if #list > 0 then
      local ours: Boxes = {}
      for _, unit in f.units do
         local land = world.landmass(unit)
         if theirs[land] then
            add_to(ours, land, unit.x, unit.z)
         end
      end
      for land, cells in ours do
         local enemy = theirs[land]
         for key, box in cells do
            local column, row = key // 65536 - 32768, key % 65536 - 32768
            for dx = -1, 1 do
               for dz = -1, 1 do
                  local other = enemy[cell_key(column + dx, row + dz)]
                  if other then
                     local gap_x = math.max(0, other.min_x - box.max_x, box.min_x - other.max_x)
                     local gap_z = math.max(0, other.min_z - box.max_z, box.min_z - other.max_z)
                     if gap_x * gap_x + gap_z * gap_z <= CONTACT * CONTACT and near(box, other) then
                        result = true
                        break
                     end
                  end
               end
               if result then
                  break
               end
            end
            if result then
               break
            end
         end
         if result then
            break
         end
      end
   end
   contacts[f] = { units = f.units, hostile = world.hostile, result = result }
   return result
end

-- The middle of the enemy soldiers on the force's landmass round its middle.
local function soldiers_middle(f: Force): Point?
   local _, list = enemy_soldiers()
   local land = world.landmass(f.center)
   local radius = ENGAGE_REACH * 2
   local x, z, n = 0, 0, 0
   for _, one in list do
      if one.land == land and world.distance(one, f.center) <= radius then
         x, z, n = x + one.x, z + one.z, n + 1
      end
   end
   return if n > 0 then { x = x / n, z = z / n } else nil
end

-- The landmass most of the force stands on: the middle of an army round
-- a bay lies on its water.
local function land_of(f: Force): number
   local counts: { [number]: number } = {}
   local land, most = world.landmass(f.center), 0
   for _, unit in f.units do
      local here = world.landmass(unit)
      local count = (counts[here] or 0) + 1
      counts[here] = count
      if count > most then
         land, most = here, count
      end
   end
   return land
end

-- Whether the point lies on water or on open land of another landmass: a
-- point on blocked ground is taken as on the landmass round it.
local function across(point: Point, land: number): boolean
   local map = c3.map
   local column = math.floor((point.x - map.origin.x) / map.cell_size)
   local row = math.floor((point.z - map.origin.z) / map.cell_size)
   if column < 0 or row < 0 or column >= map.columns or row >= map.rows then
      return false
   end
   local index = row * map.columns + column
   local kind = buffer.readu8(map.cells, index)
   return kind == 1 or kind == 0 and buffer.readi32(map.regions, index * 4) ~= land
end

-- How many enemies a think tries a land route to, nearest first, while the
-- force has none to go at.
local QUARRY_ROUTES = 4
-- Seconds an enemy no land route reached is not tried again, unless it
-- moves this far: the budget goes on to the enemies beyond it.
local UNREACHED_SECONDS = 30
local UNREACHED_MOVE = 4

type Unreached = { x: number, z: number, expires: number }
-- Each force's enemies no land route reached, by id.
local unreached: { [Force]: { [number]: Unreached } } = setmetatable({}, { __mode = "k" }) :: any

-- The enemy soldier or gun within the radius the force went at last,
-- while it is there, else the nearest it has a land route to: the force
-- keeps to one enemy it can walk to. The route, not the public map's
-- coarse cells, says what it can walk to: a soldier on a bridge or a
-- narrow shore stands on a cell the public map counts as water. Also
-- whether enemies in the radius are left to try at later thinks.
local function quarry(f: Force, radius: number): (Point?, boolean)
   local from: Entity?, closest = nil, math.huge
   for _, unit in f.units do
      local far = world.distance(unit, f.center)
      if far < closest then
         from, closest = unit, far
      end
   end
   if from == nil then
      return nil, false
   end
   local now = world.seconds
   local missed = unreached[f]
   if missed == nil then
      missed = {}
      unreached[f] = missed
   end
   for id, miss in missed do
      if now >= miss.expires then
         missed[id] = nil
      end
   end
   local near: { { entity: Entity, far: number } } = {}
   for _, entity in world.hostile do
      local fact = world.fact(entity)
      if
         not entity.visible
         or fact == nil
         or fact.building
         or not (fact.armed or fact.artillery)
         or fact.usage == Enums.ObjectUsage.Peasant
         or fact.medium ~= Enums.ObjectMedium.Land
      then
         continue
      end
      local far = world.distance(entity, f.center)
      if far > radius then
         continue
      end
      if entity.id == f.quarry then
         return { x = entity.x, z = entity.z }, false
      end
      local miss = missed[entity.id]
      if miss and world.distance(entity, miss) <= UNREACHED_MOVE then
         continue
      end
      near[#near + 1] = { entity = entity, far = far }
   end
   table.sort(near, function(a, b): boolean
      return a.far < b.far
   end)
   f.quarry = nil
   for index = 1, math.min(#near, QUARRY_ROUTES) do
      local entity = near[index].entity
      local route = c3.query.route(
         vec.xz(from.x, from.z),
         vec.xz(entity.x, entity.z),
         { medium = Enums.ObjectMedium.Land :: any }
      )
      if route.reachable then
         f.quarry = entity.id
         return { x = entity.x, z = entity.z }, false
      end
      missed[entity.id] = { x = entity.x, z = entity.z, expires = now + UNREACHED_SECONDS }
   end
   return nil, #near > QUARRY_ROUTES
end

-- Whether enemy soldiers are at the force or closing on it, their guns
-- left out of both and those across water too. Closing is the middle of
-- the soldiers round it moving nearer think after think, measured from
-- where the force stands now so that its own march is not their coming: a
-- group's velocity moved with its guns walking up to fire. Guns, and an
-- escort standing by them, shell it without coming.
function force.soldiers_coming(f: Force): boolean
   if in_contact(f) then
      return true
   end
   local now = world.seconds
   local seen = f.soldiers_seen
   if seen.think ~= now then
      seen.think = now
      local middle = soldiers_middle(f)
      local before = seen.middle
      if middle == nil then
         if before and seen.missed < UNSEEN_THINKS then
            seen.missed += 1
         else
            seen.middle, seen.closing, seen.missed = nil, 0, 0
         end
      else
         local closing = 0
         if before and now > seen.at then
            local speed = (world.distance(before, f.center) - world.distance(middle, f.center))
               / (now - seen.at)
            closing = if speed >= COMING_SPEED then seen.closing + 1 else 0
         end
         seen.middle, seen.at, seen.closing, seen.missed = middle, now, closing, 0
      end
   end
   return seen.closing >= COMING_THINKS
end

-- A goal out of the guns' reach is no defence: the guns give it only to a
-- force at home that no enemy soldiers come at (fire.directive).

-- Whether the soldiers the force fell back from are still known to stand
-- where it met them, too many for it, and in its way to the point: sent
-- that way again, riders rode at them and back again and again.
function force.turned_back_by(f: Force, toward: Point): boolean
   local back_from = f.back_from
   if back_from == nil then
      return false
   end
   local wide = f.back_reach * FELL_BACK_WIDER
   local enemy_there = 0
   for _, group in sight.groups do
      if world.distance(group, back_from) <= wide then
         enemy_there += group.strength
      end
   end
   if enemy_there <= f.strength * f.back_odds then
      return false
   end
   local dx, dz = toward.x - f.center.x, toward.z - f.center.z
   local length = dx * dx + dz * dz
   local along = if length > 0
      then math.clamp(
         ((back_from.x - f.center.x) * dx + (back_from.z - f.center.z) * dz) / length,
         0,
         1
      )
      else 0
   local nearest = { x = f.center.x + dx * along, z = f.center.z + dz * along }
   return world.distance(nearest, back_from) <= wide
end

function force.defending_home(f: Force, goal: Goal?): boolean
   if goal ~= nil and goal.disengage then
      return false
   end
   return goal ~= nil and (goal.key == "defence" or (goal.leash or 0) > 0)
      or picture.intruding > 0 and (f.job == "main" or f.job == "guard" or f.job == "reserve")
end

-- Gives the force a goal; a new goal sends it out again, once a fight it
-- is in is over: a goal changed in a fight and the fight taken up again in
-- the same think sent every part a new order, breaking off its blows. In
-- peace a new goal ends the fight at once: a fight on own ground followed
-- off it kills the men who strike there.
function force.aim(f: Force, goal: Goal?)
   local was = f.goal
   local defending = force.defending_home(f, goal)
   local resume = goal ~= nil and defending and (f.state == "retreat" or f.state == "regroup")
   if defending then
      switch.set(f.held_back, false)
   end
   if goal and was and goal.key == was.key then
      if not resume then
         was.kind, was.x, was.z, was.facing, was.leash, was.target, was.why =
            goal.kind, goal.x, goal.z, goal.facing, goal.leash, goal.target, goal.why
         was.disengage = goal.disengage
         return
      end
   end
   f.goal = goal
   f.route = nil
   if f.state == "retreat" and not resume then
      return
   end
   if f.state == "regroup" and f.held_back.on then
      return
   end
   if
      f.state == "engage"
      and goal ~= nil
      and not goal.disengage
      and world.seconds >= strategy.peace_end
   then
      return
   end
   if goal == nil then
      set(f, "hold", "no goal")
   elseif
      not resume
      and f.spread > STRUNG
      and world.distance(f.center, { x = goal.x, z = goal.z }) > STEP
   then
      set(f, "gather", goal.why)
   else
      set(f, "march", goal.why)
   end
end

-- Only the melee squads go straight to the enemy mass. The other arms
-- use that same contact point and the actual line as their reference.
local function charge_formed(f: Force, at: Point, facing: Point)
   local x, z, n, screen = 0, 0, 0, 0
   for _, part in f.parts do
      if part.key < 0 or part.key >= LOOSE_KEY then
         continue
      end
      if part.arm == "line" then
         screen += part.size
      end
      for _, id in part.ids do
         local unit = world.by_id[id]
         if unit then
            x, z, n = x + unit.x, z + unit.z, n + 1
         end
      end
   end
   local front = if n > 0 then { x = x / n, z = z / n } else f.center
   local direction = layout.toward(front, at, facing)
   local gap = world.distance(front, at)
   local supported = screen >= 18 and gap <= 26 and gap > 8
   local function offset(back: number, side: number): Point
      return world.ground(on_map {
         x = at.x - direction.x * back + direction.z * side,
         z = at.z - direction.z * back - direction.x * side,
      })
   end
   local function advance(ids: { number }, key: number, to: Point)
      if #ids == 0 then
         return
      end
      force.ordered(
         f,
         ids[1],
         c3.command.move { unit_ids = ids, to = vec.xz(to.x, to.z), attack_move = true }
      )
      f.sent[key] = { x = to.x, z = to.z, attack = true }
   end
   for _, part in f.parts do
      if part.arm == "line" then
         advance(part.ids, part.key, if n > 0 and part.key >= LOOSE_KEY then front else at)
      elseif part.arm == "shot" then
         -- A drummer at the head of the squad has no shot of his own.
         local reach = 0
         for _, id in part.ids do
            local unit = world.by_id[id]
            local fact = unit and world.fact(unit)
            if fact and fact.attack_range >= 8 then
               reach = fact.attack_range
               break
            end
         end
         -- Outside effective range and in a melee, close as one formed
         -- charge. Only a protected rank with a clear shot can stand off.
         local back = if supported then math.min(6, reach * 0.35) else 0
         advance(part.ids, part.key, if back > 0 then offset(back, 0) else at)
      elseif part.arm == "horse" then
         if not supported or #part.ids < 8 then
            advance(part.ids, part.key, at)
            continue
         end
         local wings: { { number } } = { {}, {} }
         for i, id in part.ids do
            table.insert(wings[1 + i % 2], id)
         end
         for i, wing in wings do
            local flank = offset(0, if i == 1 then -10 else 10)
            local safe = world.distance(front, flank) <= 28
               and not force.in_fire(flank)
               and world.landmass(flank) == world.landmass(front)
            advance(wing, -i, if safe then flank else at)
         end
      else
         -- A battery already in range fires together. Do not send an
         -- attack-move to a gun, or lead the screen with a short-range one.
         -- Fire on a visible gun beyond the screen. A shot at the centre
         -- of a melee also lands among the charging infantry.
         local target = c3.seen.objects {
            hostile = true,
            visible = true,
            class = Enums.BotObjectClass.Artillery,
            at = vec.xz(at.x, at.z),
            radius = 36,
            nearest = true,
            limit = 1,
         }
         local battery = if target.count > 0 then target:position(1) else nil
         local volley: { number } = {}
         local moving: { number } = {}
         for _, id in part.ids do
            local gun = world.by_id[id]
            local fact = gun and world.fact(gun)
            if not gun or not fact or units.owner(id) ~= "force" then
               continue
            end
            if
               (world.stock[Enums.ResourceKind.Coal] or 0) < fact.shot_coal
               or (world.stock[Enums.ResourceKind.Iron] or 0) < fact.shot_iron
            then
               continue
            end
            if
               battery
               and world.distance(gun, { x = battery.x, z = battery.z }) <= fact.attack_range
            then
               table.insert(volley, id)
            elseif
               screen > 0
               and gap < fact.attack_range - 12
               and world.distance(gun, at) > fact.attack_range
            then
               table.insert(moving, id)
            end
         end
         if #volley > 0 then
            force.ordered(
               f,
               volley[1],
               c3.command.attack { unit_ids = volley, target_id = target:id(1) }
            )
         end
         if #moving > 0 then
            local to = offset(world.distance(front, at) + 10, 0)
            if not force.in_fire(to) then
               force.ordered(
                  f,
                  moving[1],
                  c3.command.move { unit_ids = moving, to = vec.xz(to.x, to.z) }
               )
            end
         end
      end
   end
end

function force.act(f: Force, hold_inside: ((Point) -> boolean)?)
   if f.count == 0 then
      return
   end
   if f.state == "engage" then
      f.fight_parts += #f.parts
   end
   local goal = f.goal
   local defending = force.defending_home(f, goal)
   local on_home_ground = picture.home(f.center)
   local now = world.seconds
   local facing = facing_of(f, goal)
   local reach = math.min(f.spread, STRUNG) + ENGAGE_REACH
   -- Odds count what the team remembers; a fight starts and ends with what it sees.
   local own_near, enemy_near = intel.forces(f.center, reach)
   if
      f.job == "main"
      and goal
      and goal.kind == "attack"
      and enemy_near > 0
      and world.ally_count > 0
   then
      own_near += sight.allied(f.center, reach)
   end
   local in_sight, seen_far, at_far = intel.groups(f.center, reach, reach * 2)
   -- The middle of enemies on both shores of water lies on the water: sent
   -- there, the army stood at whichever shore was nearest it, and went round
   -- to the other shore and back as the middle moved. It goes at one enemy
   -- it can walk to instead, and lets go of those it cannot reach.
   local land = if at_far then land_of(f) else 0
   if at_far and across(at_far, land) then
      local found, untried = quarry(f, reach * 2)
      at_far = found
      -- Enemies it has not tried yet may be the ones firing on it: the
      -- force holds the fight where it stands until it has tried them all.
      if at_far == nil and untried then
         at_far = f.center
      elseif at_far == nil then
         in_sight, seen_far = 0, 0
      end
   else
      f.quarry = nil
   end
   -- Shooting from the wall is safe even when the enemy is in reach.
   -- A charge at the same enemy would walk through the gate.
   if hold_inside and goal and at_far and not hold_inside(at_far) then
      if goal.kind == "attack" then
         at_far = goal
      else
         in_sight, seen_far, at_far = 0, 0, nil
         if f.state == "engage" then
            set(f, "hold", goal.why)
            f.ordered = nil
         end
      end
   end
   -- An army opening a wall fights only an enemy that can come at it:
   -- charged at soldiers behind the wall it walked into the wall, and its
   -- breachers left the piece they were opening.
   local breaching = goal ~= nil and string.sub(goal.key, 1, 7) == "breach:"
   if
      breaching
      and at_far
      and f.state ~= "engage"
      and not c3.query.route(
         vec.xz(f.center.x, f.center.z),
         vec.xz(at_far.x, at_far.z),
         { known_buildings = true }
      ).reachable
   then
      in_sight, seen_far, at_far = 0, 0, nil
   end
   local state = f.state
   local back_from = f.back_from
   if f.held_back.on and back_from then
      local enemy_there = 0
      local wide = f.back_reach * FELL_BACK_WIDER
      for _, group in sight.groups do
         if world.distance(group, back_from) <= wide then
            enemy_there += group.strength
         end
      end
      local mounted = f.job == "riders" or f.job == "scouts"
      local ready = not mounted
         or (
            state == "regroup"
            and now - f.since >= REGROUP_SECONDS
            and in_sight == 0
            and world.distance(f.center, f.rally) <= GATHER_RADIUS
         )
      local timeout = if mounted then MOUNTED_RETRY else FELL_BACK_MOST
      switch.step(
         f.held_back,
         false,
         ready and (enemy_there <= f.strength * f.back_odds or now - f.held_back.since >= timeout),
         FELL_BACK
      )
   end

   if state == "retreat" then
      if world.distance(f.center, f.rally) <= GATHER_RADIUS then
         set(f, "regroup", "fell back")
      else
         form(f, f.rally, layout.toward(f.rally, f.center), false)
      end
      return
   end

   -- A force stepping out of the guns' fire walks there at once and as it
   -- can: a fight on the way, or a march that waits for its slowest part,
   -- keeps it in the fire.
   if goal and goal.disengage and not defending then
      local target = { x = goal.x, z = goal.z }
      local far = world.distance(f.center, target)
      if far <= ARRIVED then
         set(f, "hold", goal.why)
      elseif state ~= "march" and (state ~= "hold" or far > ARRIVED * 2) then
         set(f, "march", goal.why)
      end
      form(f, target, facing, false)
      return
   end

   if state == "regroup" and f.held_back.on and not defending then
      form(f, f.rally, layout.toward(f.rally, f.center), false)
      return
   end

   -- Riders and scouts do not fight soldiers. Back at the rally with the
   -- soldiers still in sight they stand there: sent back each think, they
   -- turned between falling back and regrouping.
   if
      not defending
      and (f.job == "riders" or f.job == "scouts")
      and in_sight > f.strength * FLEE_ODDS
      and (goal == nil or goal.key ~= "threat" or in_sight > f.strength * 1.5)
   then
      if state ~= "regroup" then
         fall_back(f, "soldiers ahead", reach, FLEE_ODDS * FLEE_CLEAR)
      end
      return
   end

   -- A force forming on the beach it landed on has the sea at its back:
   -- it fights there. Falling back, the first off the ferries walked away
   -- under fire and a wave bled hundreds before it had formed.
   local forming = goal ~= nil and goal.key == "ashore:form"
   -- Off own ground a force does not take a fight it cannot win.
   if
      in_sight > 0
      and state ~= "engage"
      and f.job ~= "guard"
      and not on_home_ground
      and not defending
      and not forming
      and enemy_near > own_near * AVOID_ODDS
   then
      fall_back(f, "outnumbered", reach, OUTNUMBERED_CLEAR)
      return
   end

   -- A fight comes to a force wherever it stands; in peace only on own
   -- ground, the one place peace lets it strike.
   if
      in_sight > 0
      and state ~= "engage"
      and (world.seconds >= strategy.peace_end or on_home_ground)
   then
      local leash = goal and goal.leash
      if leash == nil or world.distance(f.center, world.home) <= leash then
         f.engaged_with = f.strength
         set(f, "engage", "enemy in reach")
         state = "engage"
      end
   end

   if state == "engage" then
      local lost = f.strength < f.engaged_with * RETREAT_LOSS
      if
         lost
         and own_near < enemy_near * RETREAT_ODDS
         and f.job ~= "guard"
         and not on_home_ground
         and not defending
         and not forming
      then
         fall_back(f, "losing the fight", reach, LOSING_CLEAR)
         return
      end
      local seen, at = seen_far, at_far
      if seen == 0 or at == nil then
         -- At its target with no enemy in sight, a force brings the building down.
         -- Never in peace: a shot from off the enemy's ground at what stands
         -- on it kills the shooter.
         local target = goal and goal.target
         if
            goal
            and target
            and world.seconds >= strategy.peace_end
            and world.distance(f.center, { x = goal.x, z = goal.z }) <= ARRIVED * 2
         then
            local row = c3.seen.object(target)
            if row == nil or not row:hostile(1) then
               set(f, "hold", "target clear")
               return
            end
            if row:visible(1) and now - f.struck >= STRIKE_SECONDS then
               local leader, order = capture.order(f.units, row)
               if leader and order then
                  force.ordered(f, leader, order)
               else
                  local ids: { number } = {}
                  for _, unit in f.units do
                     ids[#ids + 1] = unit.id
                  end
                  force.ordered(f, ids[1], c3.command.attack { unit_ids = ids, target_id = target })
               end
               f.struck = now
               f.ordered = nil
            end
            return
         end
         set(f, "regroup", "fight over")
         return
      end
      local leash = goal and goal.leash
      if leash then
         if world.distance(f.center, world.home) > leash then
            set(f, "retreat", "beyond the leash")
            form(f, f.rally, layout.toward(f.rally, f.center), false)
            return
         end
         -- An enemy beyond the leash is fought from its edge.
         local far = world.distance(at, world.home)
         if far > leash then
            local home = world.home
            at = {
               x = home.x + (at.x - home.x) / far * leash,
               z = home.z + (at.z - home.z) / far * leash,
            }
         end
      end
      -- A force sent to stand at a point meets what comes out of the guns'
      -- reach there and never follows it back into that reach: charged
      -- after, a town's army met an escort beside its guns and the guns
      -- shelled it the while.
      if
         goal
         and goal.kind == "hold"
         and not (defending and force.soldiers_coming(f))
         and force.in_fire(at)
      then
         local stand = { x = goal.x, z = goal.z }
         if not force.in_fire(stand) then
            form(f, stand, facing, false)
            return
         end
      end
      local charge = if goal
            and goal.key == "threat"
            and picture.home(at)
         then HOME_CHARGE_ODDS
         else CHARGE_ODDS
      if own_near < enemy_near * charge and not (goal and goal.target and seen == 0) then
         -- A stand off own ground that the enemy does not come on to is a
         -- slow bleed under its fire: the force steps back out of sight.
         if
            now - f.since >= STANDOFF_SECONDS
            and f.job ~= "guard"
            and not on_home_ground
            and not defending
            and not forming
         then
            set(f, "retreat", "standoff")
            form(f, f.rally, layout.toward(f.rally, f.center), false)
            return
         end
      end
      -- The main army charges formed: every part, a squad as a squad and so
      -- keeping its formation's bonus, goes into the enemy mass with an
      -- attack-move, aimed again as the mass moves. Slots on the enemy's
      -- line left most of it out of reach (ladder against the old Hetman,
      -- seeds 71 to 74 from both seats: squads in reach 15% -> 26%, town
      -- kill ratio 0.67 -> 0.89; a blob without squads made 0.78).
      if (f.job :: string) == "main" then
         -- At a siege the army fights what comes out to it, not inside the
         -- town's fire (war/siege).
         if
            goal
            and string.sub(goal.key, 1, 6) == "siege:"
            and c3.query.danger(vec.xz(at.x, at.z), Enums.ObjectMedium.Land).buildings > 0
         then
            form(f, { x = goal.x, z = goal.z }, facing, false)
            return
         end
         local interval = if defending
            then CHARGE_AIM_SECONDS
            else personality.interval("contact", CHARGE_AIM_SECONDS, f.charged)
         if now - f.charged >= interval then
            f.charged = now
            charge_formed(f, at, facing)
         end
         return
      end
      -- Contact is one wave: the block's anchor goes forward to the enemy's
      -- line and every part takes an attack-move to its own slot there in
      -- one think; the wave stays where it went in, so no part is turned
      -- after the enemy's middle, and a part that joins later takes its slot.
      local wave = f.wave
      if wave == nil then
         local from = f.anchor or f.center
         local toward = layout.toward(from, at, facing)
         local ahead = math.max(0, (at.x - from.x) * toward.x + (at.z - from.z) * toward.z)
         local made = {
            x = from.x + toward.x * ahead,
            z = from.z + toward.z * ahead,
            fx = toward.x,
            fz = toward.z,
         }
         f.wave = made
         wave = made
         c3.report("wave", {
            force = f.id,
            job = f.job,
            parts = #f.parts,
            x = math.round(made.x),
            z = math.round(made.z),
         })
      end
      assert(wave, "a wave was made above")
      form(f, { x = wave.x, z = wave.z }, { x = wave.fx, z = wave.fz }, true, math.huge, math.huge)
      return
   end

   if state == "regroup" then
      -- The force closes on where it stood when it began to regroup.
      local was = f.ordered
      form(f, if was then { x = was.x, z = was.z } else f.center, facing, false)
      -- It goes out again once the reason it fell back for has left it.
      if
         now - f.since >= REGROUP_SECONDS
         and (f.spread <= STRUNG or now - f.since >= GATHER_SECONDS)
         and not f.held_back.on
      then
         if goal then
            set(f, "march", goal.why)
         else
            set(f, "hold", "no goal")
         end
      end
      return
   end

   if goal == nil then
      form(f, f.rally, facing, false)
      return
   end
   local target = { x = goal.x, z = goal.z }

   if state == "gather" then
      local anchor = f.ordered and { x = f.ordered.x, z = f.ordered.z } or f.center
      form(f, anchor, facing, false)
      if gathered(f, anchor) or now - f.since >= GATHER_SECONDS then
         set(f, "march", goal.why)
      end
      return
   end

   if state == "march" then
      if world.distance(f.center, target) <= ARRIVED then
         if goal.kind == "attack" and (in_sight > 0 or goal.target) then
            f.engaged_with = f.strength
            set(f, "engage", "at the target")
         elseif goal.kind == "attack" then
            set(f, "hold", "target clear")
         else
            set(f, "hold", goal.why)
         end
         return
      end
      -- The body moves from step to step at its slowest squad's pace: the
      -- next step waits until most of it reached the last.
      -- Reinforcements walk straight to the army they join.
      if f.job == "reserve" then
         form(f, target, facing, false)
         return
      end
      local was = f.ordered
      -- A loose mounted party has no line to dress. Ride through the
      -- workers before their defenders arrive, still checking for contact.
      if
         f.job == "riders"
         and goal.kind == "attack"
         and not defending
         and world.distance(f.center, target) <= STAGE
      then
         form(
            f,
            target,
            layout.toward(f.center, target, facing),
            true,
            ENGAGE_RENEW_SECONDS,
            ENGAGE_BAND
         )
         return
      end
      -- Short of an enemy target it gathers once more and goes in together.
      -- Not short of a wall it opens: it stands short of it already.
      if
         goal.kind == "attack"
         and f.job ~= "riders"
         and not defending
         and not breaching
         and f.staged ~= goal.key
         and world.distance(f.center, target) <= STAGE + STEP
      then
         local toward = layout.toward(target, f.center)
         local stage = world.ground(
            { x = target.x + toward.x * STAGE, z = target.z + toward.z * STAGE },
            world.landmass(f.center)
         )
         local facing_in = layout.toward(stage, target, facing)
         local at_stage = was ~= nil
            and math.abs(was.x - stage.x) + math.abs(was.z - stage.z) <= STEP / 2
         if at_stage and was and (gathered(f, stage) or now - was.at >= STAGE_SECONDS) then
            f.staged = goal.key
            f.engaged_with = f.strength
            set(f, "engage", "going in together")
            form(f, target, facing_in, true, ENGAGE_RENEW_SECONDS, ENGAGE_BAND)
            return
         end
         if not at_stage then
            form(f, stage, facing_in, false, 1)
         end
         return
      end
      -- The block walks as one: its anchor moves on a short step along the
      -- way once every part stands near its slot (or a while has passed),
      -- so it goes at the slowest part's pace; each part follows its slot.
      local anchor = f.anchor or f.center
      local heading = if was then { x = was.fx, z = was.fz } else facing
      if now - f.advanced >= CATCH_UP_SECONDS or not behind(f) then
         local next_point = step_toward(f, goal, anchor, ADVANCE)
         heading = layout.toward(anchor, next_point, heading)
         anchor = next_point
         f.advanced = now
      end
      form(f, anchor, heading, false, 1)
      return
   end

   -- hold
   if world.distance(f.center, target) > ARRIVED * 2 then
      set(f, "march", goal.why)
      return
   end
   form(f, target, facing, false)
end

function force.draw(f: Force)
   local colors = {
      guard = 0x40a0ff,
      main = 0x40ff40,
      reserve = 0x208020,
      riders = 0xffd040,
      scouts = 0xffffff,
      landing = 0xff80ff,
      garrison = 0x80c0ff,
      transit = 0xc080ff,
   }
   local at = vec.xz(f.center.x, f.center.z)
   c3.draw { at = at, radius = math.max(4, f.spread), color = colors[f.job] }
   c3.draw { at = at, text = f.job .. " " .. f.state .. ": " .. f.why, color = colors[f.job] }
   local goal = f.goal
   if goal then
      c3.draw { at = at, to = vec.xz(goal.x, goal.z), color = colors[f.job] }
   end
end

return force
