--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Enemy guns and towers as the team knows them, the own soldiers their fire
-- kills, and what a force under that fire does. A force that loses men to
-- it stops walking into it: guns that stand near and lightly escorted it
-- storms with foot and horse together, walking onto them to take them and
-- fighting only an escort that keeps them from being taken; else it steps
-- back out of their reach and holds there. Players do the same within
-- seconds of the first deaths; an army that kept to its point under the
-- shells lost whole armies to a few guns. The points the forces gather
-- and wait at keep out of the guns' reach and off ground they killed on,
-- and off ground scarred by the town's other losses (war/scars).
-- Only what the team knows counts: the guns and towers it saw, a field gun
-- for a while after it was last seen, and its own men killed from beyond
-- its sight with no enemy seen near them.
local Enums = require "@lib/enums"
local vec = require "@lib/vec"
local world = require "@pkg/world"
type Point = world.Point
type Entity = world.Entity
local units = require "@pkg/units"
local levels = require "@pkg/levels"
local intel = require "@pkg/war/intel"
local sight = require "@pkg/war/sight"
local layout = require "@pkg/war/layout"
local strategy = require "@pkg/war/strategy"
local scars = require "@pkg/war/scars"
local force = require "@pkg/war/force"
type Force = force.Force
local memory = require "@pkg/strategy/memory"
type Goal = force.Goal
type Part = layout.Part

-- A known enemy gun or armed building: where it stands, how far it fires,
-- whether soldiers can take it, and its force as war/intel weighs it.
export type Gun = {
   id: number,
   x: number,
   z: number,
   reach: number,
   tower: boolean,
   capturable: boolean,
   visible: boolean,
   force: number,
}
-- An own soldier the guns killed: where, when, and the force it was in.
type Loss = { x: number, z: number, at: number, job: string }
-- A cell the guns hit, or something the team did not see.
type Hit = { x: number, z: number, at: number, seen: boolean }
-- A storm: the parts that go at the guns, the gun each goes for, where it
-- was sent and when it came up to its gun.
type Storm = {
   parts: {
      {
         ids: { number },
         squad: number,
         gun: number,
         sent: Point?,
         at: number,
         near: number?,
         fighting: boolean,
         from: Force,
      }
   },
   guns: { number },
   strength: number,
   battery: number,
   -- The guns' middle and their own force, for the escort seen round them.
   middle: Point,
   own: number,
}
-- An episode of fire on a force: the storm it makes or the pullback, and
-- where its men fell; the goal it was driven off, and where that was.
type Episode = {
   kind: "storm" | "pullback",
   since: number,
   last_loss: number,
   point: Point,
   facing: Point,
   storm: Storm?,
   from: string?,
   zone: Point,
   aim: Point?,
}

local fire = {
   -- The task the storming party is claimed by.
   TASK = "storm",
   -- The guns and armed buildings that count this think.
   guns = {} :: { Gun },
   -- Own soldiers lost to them and to anything, and what was done about it,
   -- over the match.
   lost = 0,
   lost_all = 0,
   charges = 0,
   pullbacks = 0,
   rally_moves = 0,
   captured = 0,
   killed = 0,
}

local DIED = Enums.BotEventKind.Died :: any
local ATTACKED = Enums.BotEventKind.Attacked :: any
local OWNER_CHANGED = Enums.BotEventKind.OwnerChanged :: any
local SEEN_DYING = Enums.BotEventKind.SeenDying :: any
local Usage = Enums.ObjectUsage
local ARTILLERY = Enums.BotObjectClass.Artillery
local TASK = fire.TASK

-- A death this near a cell the guns hit within so many seconds is theirs:
-- an attacked row stands at its fog cell's middle.
local HIT_NEAR = 9
local HIT_SECONDS = 5
-- So many of a force's men lost to the guns within so many seconds stop
-- its advance.
local TRIGGER = 3
local WINDOW = 10
local ASSAULT_WINDOW = 45
local ASSAULT_LOSS_SHARE = 0.05
local ASSAULT_ODDS = 1.5
local ASSAULT_REACH = 75
-- Losses are kept this long. A field gun counts so long after it was last
-- seen: it may have been moved on since. A man killed by what the team did
-- not see counts as the guns' with no enemy seen this near him.
local KEEP_SECONDS = 180
local GUN_MEMORY = 90
local UNSEEN_CLEAR = 30
-- Guns firing on the dead: those whose reach, and this slack, covers them.
local FIRING_SLACK = 6
-- Guns are stormed when they stand within their reach (at least this) and
-- the margin of where the men fall, their escort within this radius of
-- them, by a party of at least this force and of the escort times the
-- strike odds times this safety, foot at least this share of it. An escort
-- up to this force is walked past onto the guns; a stronger one is fought
-- through. Guns seen in reach before they kill are stormed only so lightly
-- escorted: a strong escort is the enemy's army, the force's own fight.
local STORM_REACH = 40
local ESCORT_RADIUS = 18
local PARTY_LEAST = 120
local PARTY_SAFETY = 1.5
local PARTY_FOOT = 0.5
-- Loose soldiers split over the guns in groups of at least this many. So
-- many of a part walk onto its gun to take it, the rest wait this far off:
-- a gun taken blows up more often than not, and kills who stands on it.
local SPLIT_LEAST = 3
local CAPTORS = 1
local STAND_OFF = 10
local RESEND_SECONDS = 5
local LIGHT_ESCORT = 100
-- A part this near its gun stands on it; a gun still not taken so many
-- seconds after is protected and is fought for. A part is sent again when
-- its gun moved this far. A storm ends after so many seconds, or once the
-- party lost this share of itself.
local ON_GUN = 4
local TAKE_SECONDS = 8
local RESEND = 4
local STORM_SECONDS = 75
local STORM_LOSS = 0.6
-- Own guns are told to answer the enemy's this often.
local BATTERY_SECONDS = 10
-- A force steps back this far beyond the reach of the guns firing on it,
-- and holds there until it has lost no man to them for so many seconds;
-- the goal it was driven off is then given up for a while (SHUN_SECONDS),
-- and its points keep out of the reach (fire.safe).
-- With no gun known it steps back this far towards home.
local MARGIN = 10
local HOLD_SECONDS = 40
local BLIND_STEP = 40
-- A goal pulled back from is given up for so long.
local SHUN_SECONDS = 150
-- The search for ground out of the guns' reach: rings so far apart, so
-- many points a ring, out to so far.
local RING_STEP = 10
local RING_POINTS = 16
local SEARCH = 160
-- Ground the guns scarred this deep (war/scars: a soldier they killed
-- leaves one, fading by half every few minutes) is theirs, whether the
-- guns are known or not.
local BEATEN = 3
-- A gathering point moved off such ground goes back to its own place once
-- that is this much further out of reach than a point needs to be, and
-- its scars have faded to this share of the depth that moved it.
local RETURN_SLACK = 5
local RETURN_SHARE = 0.5
-- A gathering point moves at most this far: with no ground out of the fire
-- nearer, the guns stand at the town with the enemy's army, and a rally
-- carried off from it left the town to that army.
local SHIFT_MOST = 30

local losses: { Loss } = {}
local hits: { Hit } = {}
-- The force each own soldier was in last think, by its id.
local member_of: { [number]: string } = {}
local episodes: { [string]: Episode } = {}
-- Gathering points moved out of the fire, by their name: where each would
-- stand, where it was moved to, and how scarred that was then.
local moved: { [string]: { raw: Point, safe: Point, scar: number } } = {}
-- Gathering points with no ground out of the fire near enough, by their
-- name: where and when that was found, searched again after so long.
local stuck: { [string]: { raw: Point, at: number } } = {}
local STUCK_SECONDS = 10

-- Whether a definition's fire counts as the guns': artillery, or an armed building.
local function big_gun(fact: world.Fact?): boolean
   return fact ~= nil and fact.armed and (fact.artillery or fact.building)
end

local function soldier(fact: world.Fact?): boolean
   return fact ~= nil and fact.armed and not fact.building and fact.usage ~= Usage.Peasant
end

local function read_guns()
   local guns: { Gun } = {}
   -- Armed buildings do not move: one seen stands where it was seen.
   for _, entity in world.strongholds do
      local fact = world.fact(entity)
      if fact == nil or not fact.armed or fact.attack_range <= 0 then
         continue
      end
      guns[#guns + 1] = {
         id = entity.id,
         x = entity.x,
         z = entity.z,
         reach = fact.attack_range,
         tower = true,
         capturable = false,
         visible = entity.visible,
         force = 50,
      }
   end
   local rows = c3.seen.objects { hostile = true, class = ARTILLERY }
   local clock = c3.turn()
   for index = 1, rows.count do
      if (clock.tick - rows:seen_tick(index)) / clock.ticks_per_second > GUN_MEMORY then
         continue
      end
      local fact = world.fact_of(world.name(rows:definition(index)))
      if fact == nil or not fact.armed or fact.medium ~= Enums.ObjectMedium.Land then
         continue
      end
      local at = rows:position(index)
      guns[#guns + 1] = {
         id = rows:id(index),
         x = at.x,
         z = at.z,
         reach = fact.attack_range,
         tower = false,
         capturable = fact.capturable,
         visible = rows:visible(index),
         force = intel.force_of(fact),
      }
   end
   fire.guns = guns
end

-- The guns whose reach covers a point.
local function firing_on(at: Point): { Gun }
   local list: { Gun } = {}
   for _, gun in fire.guns do
      if world.distance(gun, at) <= gun.reach + FIRING_SLACK then
         list[#list + 1] = gun
      end
   end
   return list
end

local function read_events()
   local events = world.events
   if events == nil then
      return
   end
   local now = world.seconds
   local own = c3.seat.slot
   for index = 1, events.count do
      local kind = events:kind(index) :: any
      if kind == ATTACKED and events:slot(index) == own then
         local seen = events:other(index) ~= 0
         if not seen or big_gun(world.fact_of(world.name(events:definition(index)))) then
            local at = events:position(index)
            hits[#hits + 1] = { x = at.x, z = at.z, at = now, seen = seen }
         end
      end
   end
   local fed = (world.stock[Enums.ResourceKind.Food] or 0) > 0
   for index = 1, events.count do
      local kind = events:kind(index) :: any
      if kind == DIED and events:slot(index) == own then
         if not soldier(world.fact_of(world.name(events:definition(index)))) then
            continue
         end
         fire.lost_all += 1
         local at = events:position(index)
         local pt: Point = { x = at.x, z = at.z }
         local soldiers_near: boolean? = nil
         local by_guns = false
         for _, hit in hits do
            if
               now - hit.at > HIT_SECONDS
               or math.abs(hit.x - at.x) > HIT_NEAR
               or math.abs(hit.z - at.z) > HIT_NEAR
            then
               continue
            end
            -- What the team did not see hit him: the guns', unless enemy
            -- soldiers are seen near enough to have done it.
            if not hit.seen then
               if soldiers_near == nil then
                  soldiers_near = intel.groups(pt, UNSEEN_CLEAR, UNSEEN_CLEAR) > 0
               end
               if soldiers_near then
                  continue
               end
            end
            by_guns = true
            break
         end
         -- A shot that kills a soldier outright leaves no wounded hit row:
         -- while fed, credit it to the guns when no enemy soldiers stand near
         -- enough to have killed him.
         if not by_guns and fed then
            if soldiers_near == nil then
               soldiers_near = intel.groups(pt, UNSEEN_CLEAR, UNSEEN_CLEAR) > 0
            end
            if not soldiers_near then
               by_guns = true
            elseif #firing_on(pt) > 0 and intel.groups(pt, 15, 15) == 0 then
               by_guns = true
            end
         end
         if by_guns then
            fire.lost += 1
            losses[#losses + 1] =
               { x = at.x, z = at.z, at = now, job = member_of[events:id(index)] or "" }
            scars.gun_death(pt)
         end
      elseif kind == OWNER_CHANGED and events:slot(index) == own and events:other(index) ~= own then
         local fact = world.fact_of(world.name(events:definition(index)))
         if fact and fact.artillery then
            fire.captured += 1
         end
      elseif kind == SEEN_DYING and events:slot(index) ~= own then
         local fact = world.fact_of(world.name(events:definition(index)))
         if fact and fact.artillery then
            fire.killed += 1
         end
      end
   end
end

local function prune()
   local now = world.seconds
   local kept: { Hit } = {}
   for _, hit in hits do
      if now - hit.at <= HIT_SECONDS then
         kept[#kept + 1] = hit
      end
   end
   hits = kept
   local still: { Loss } = {}
   for _, loss in losses do
      if now - loss.at <= KEEP_SECONDS then
         still[#still + 1] = loss
      end
   end
   losses = still
end

-- What the team knows of the guns and what they killed since the last
-- think. forces: every force, whose members of the last think the dead
-- are counted against.
function fire.observe(list: { Force })
   read_guns()
   read_events()
   prune()
   table.clear(member_of)
   for _, f in list do
      for _, unit in f.units do
         member_of[unit.id] = f.job
      end
   end
   for job, episode in episodes do
      local storm = episode.storm
      if storm then
         for _, part in storm.parts do
            for _, id in part.ids do
               member_of[id] = job
            end
         end
      end
   end
end

-- Whether the guns killed enough near a point lately to make it theirs.
local function beaten(point: Point): boolean
   return scars.guns_at(point) >= BEATEN
end

-- Whether a point is in the reach of a gun that counts, and so far beyond,
-- or on ground the guns killed on.
function fire.covered(point: Point, margin: number?): boolean
   local extra = margin or MARGIN
   for _, gun in fire.guns do
      local dx, dz = gun.x - point.x, gun.z - point.z
      local reach = gun.reach + extra
      if dx * dx + dz * dz <= reach * reach then
         return true
      end
   end
   return beaten(point)
end

-- Whether a point is covered (fire.covered), or its scars are this deep.
local function shunned(point: Point, margin: number?, depth: number): boolean
   return fire.covered(point, margin) or depth < math.huge and scars.at(point) >= depth
end

-- The nearest ground of the point's landmass out of every gun's reach,
-- and with a depth, of scars that deep, found on rings round it out to
-- most (SEARCH by default); towards home among the nearest. With no
-- ground clear of the scars, the least scarred out of the guns' reach once
-- it is scarred under this share of the point; else the point itself: a
-- lost fight scars wider than a gathering point moves.
local LESS_SCARRED = 0.8
-- A town's rally belongs between home and the front. Troops ahead of that
-- front may still find their nearest cover on a flank or beyond the guns.
local function in_front(point: Point, threat: Point?, bounded: boolean?): boolean
   if not threat then
      return true
   end
   local dx, dz = threat.x - world.home.x, threat.z - world.home.z
   local along = (point.x - world.home.x) * dx + (point.z - world.home.z) * dz
   return along >= 0 and (not bounded or along <= dx * dx + dz * dz)
end

local function clear_of(
   point: Point,
   margin: number?,
   most: number?,
   depth: number?,
   front: Point?,
   bounded: boolean?
): Point
   local deep = depth or math.huge
   if not shunned(point, margin, deep) then
      return point
   end
   local land = world.landmass(point)
   local home = world.home
   local threat = if bounded or in_front(point, front) then front else nil
   local lesser: Point?, lesser_scar =
      nil, if deep < math.huge then scars.at(point) * LESS_SCARRED else -1
   for ring = RING_STEP, most or SEARCH, RING_STEP do
      local best: Point?, least = nil, math.huge
      for step = 0, RING_POINTS - 1 do
         local turn = step * 2 * math.pi / RING_POINTS
         local spot = world.ground(
            { x = point.x + math.cos(turn) * ring, z = point.z + math.sin(turn) * ring },
            land
         )
         if
            not in_front(spot, threat, bounded)
            or world.landmass(spot) ~= land
            or fire.covered(spot, margin)
         then
            continue
         end
         local scar = if deep < math.huge then scars.at(spot) else 0
         if scar >= deep then
            if scar < lesser_scar then
               lesser, lesser_scar = spot, scar
            end
            continue
         end
         local far = world.distance(spot, home)
         if far < least then
            best, least = spot, far
         end
      end
      if best then
         return best
      end
   end
   return lesser or point
end

-- How deep a point stands in the guns' reach and its margin, the deepest
-- gun's; none, zero or less.
local function depth_in_reach(point: Point): number
   local deepest = -math.huge
   for _, gun in fire.guns do
      deepest = math.max(deepest, gun.reach + MARGIN - world.distance(gun, point))
   end
   return if beaten(point) then math.max(deepest, 0) else deepest
end

-- The enemies a fallback point keeps its distance from: the front given,
-- the enemy groups known on the point's landmass, and with neither, the
-- nearest enemy start there.
local function enemies_round(land: number, front: Point?): { Point }
   local list: { Point } = {}
   if front then
      list[#list + 1] = front
   end
   for _, group in sight.groups do
      if group.landmass == land and group.foot + group.horse > 0 then
         list[#list + 1] = group
      end
   end
   if #list == 0 then
      local nearest: Point?, least = nil, math.huge
      for _, start in world.enemy_starts do
         local far = world.distance(start, world.home)
         if world.landmass(start) == land and far < least then
            nearest, least = start, far
         end
      end
      if nearest then
         list[1] = nearest
      end
   end
   return list
end

-- The nearest ground of the point's landmass out of every gun's reach, on
-- rings out to SEARCH, towards home among the nearest, never past an
-- enemy's line as seen from home nor nearer it than home is; with none
-- clear, the least deep in their reach there. A spot past one front led
-- the army through another's line.
local function home_side(point: Point, front: Point?): Point
   local land = world.landmass(point)
   local home = world.home
   local enemies = enemies_round(land, front)
   local keep: { number } = {}
   for index, enemy in enemies do
      keep[index] = world.distance(home, enemy)
   end
   -- Past an enemy's line as seen from home, or nearer it than home.
   local function toward_enemy(spot: Point): boolean
      for index, enemy in enemies do
         local dx, dz = enemy.x - home.x, enemy.z - home.z
         if
            (spot.x - home.x) * dx + (spot.z - home.z) * dz > dx * dx + dz * dz
            or world.distance(spot, enemy) < keep[index]
         then
            return true
         end
      end
      return false
   end
   local least: Point?, least_depth = nil, depth_in_reach(point)
   for ring = RING_STEP, SEARCH, RING_STEP do
      local best: Point?, nearest = nil, math.huge
      for step = 0, RING_POINTS - 1 do
         local turn = step * 2 * math.pi / RING_POINTS
         local spot = world.ground(
            { x = point.x + math.cos(turn) * ring, z = point.z + math.sin(turn) * ring },
            land
         )
         if world.landmass(spot) ~= land then
            continue
         end
         if toward_enemy(spot) then
            continue
         end
         local depth = depth_in_reach(spot)
         if depth > 0 then
            if depth < least_depth then
               least, least_depth = spot, depth
            end
            continue
         end
         local far = world.distance(spot, home)
         if far < nearest then
            best, nearest = spot, far
         end
      end
      if best then
         return best
      end
   end
   return least or point
end

-- A point where a force gathers or waits, by its name, out of the guns'
-- fire and off scarred ground: moved to the nearest ground clear of both
-- while its own place is not, and kept there while that holds. scarred:
-- false where the point goes to meet an enemy, whose fight scars it.
function fire.safe(point: Point, name: string, scarred: boolean?, front: Point?): Point
   if not in_front(point, front, true) then
      point = world.home
   end
   local depth = if scarred == false then math.huge else scars.SCARRED
   local held = moved[name]
   -- A moved point serves while it is out of the guns' reach and its scars
   -- grew by less than the depth since it was taken.
   local function serves(spot: Point, scar: number): boolean
      return in_front(spot, front, true)
         and not fire.covered(spot, 0)
         and (depth == math.huge or scars.at(spot) < scar + depth)
   end
   if not shunned(point, nil, depth) then
      if
         held
         and shunned(point, MARGIN + RETURN_SLACK, depth * RETURN_SHARE)
         and serves(held.safe, held.scar)
      then
         return held.safe
      end
      if held then
         c3.report(
            "fire-point",
            { point = name, x = math.round(point.x), z = math.round(point.z), back = true }
         )
      end
      moved[name] = nil
      return point
   end
   if
      held
      and world.distance(held.raw, point) <= RING_STEP * 2
      and serves(held.safe, held.scar)
   then
      return held.safe
   end
   local tried = stuck[name]
   if
      tried
      and world.seconds - tried.at < STUCK_SECONDS
      and world.distance(tried.raw, point) <= RING_STEP * 2
   then
      return point
   end
   -- Moved off scars, it goes where they are under the depth it comes back
   -- at, not to the edge of the depth that moved it.
   local safe = clear_of(point, nil, SHIFT_MOST, depth * RETURN_SHARE, front, true)
   if safe == point or fire.covered(safe) then
      -- Nothing near and before the front is clear: the nearest ground out
      -- of every gun's reach on home's side of the enemy, else the least
      -- covered there. A point still deep in their reach drew the army back
      -- into their fire each time it held there; one past the enemy led it
      -- through their line.
      safe = home_side(point, front)
   end
   -- A spot clear of the guns serves, and with none clear the one less deep
   -- in their reach; with no guns known, coverage is no measure at all.
   local better = safe ~= point
      and (not fire.covered(safe) or depth_in_reach(safe) < depth_in_reach(point))
   if not better then
      moved[name] = nil
      stuck[name] = { raw = point, at = world.seconds }
      return point
   end
   stuck[name] = nil
   moved[name] =
      { raw = point, safe = safe, scar = if depth < math.huge then scars.at(safe) else 0 }
   fire.rally_moves += 1
   c3.report("fire-point", {
      point = name,
      x = math.round(safe.x),
      z = math.round(safe.z),
      from_x = math.round(point.x),
      from_z = math.round(point.z),
      beaten = beaten(point),
      scars = math.round(scars.at(point)),
      back = false,
   })
   return safe
end

-- The force's losses to the guns within the window, their middle, and
-- when it last lost a man to them.
local function recent(job: string, seconds: number): (number, Point?, number)
   local count, x, z, latest = 0, 0, 0, -math.huge
   local now = world.seconds
   for _, loss in losses do
      if loss.job ~= job then
         continue
      end
      latest = math.max(latest, loss.at)
      if now - loss.at <= seconds then
         count += 1
         x += loss.x
         z += loss.z
      end
   end
   if count == 0 then
      return 0, nil, latest
   end
   return count, { x = x / count, z = z / count }, latest
end

local function part_force(part: Part): number
   local total = 0
   for _, id in part.ids do
      local unit = world.by_id[id]
      if unit then
         total += intel.force(unit)
      end
   end
   return total
end

local function part_middle(ids: { number }): Point?
   local x, z, n = 0, 0, 0
   for _, id in ids do
      local unit = world.by_id[id]
      if unit then
         x, z, n = x + unit.x, z + unit.z, n + 1
      end
   end
   if n == 0 then
      return nil
   end
   return { x = x / n, z = z / n }
end

-- A part of the party and the force it was taken from.
type Chosen = { part: Part, from: Force }

-- The party that storms the guns: the horse of the force and of the riders
-- near, and the foot nearest the guns, until it holds the force wanted and
-- foot its share of that; nil when they have not that much. Horse alone
-- takes no gun its escort holds; foot alone comes up too slowly.
local function pick_party(
   f: Force,
   riders: Force?,
   at: Point,
   reach: number,
   wanted: number
): ({ Chosen }?, number)
   local candidates: { { one: Chosen, far: number, horse: boolean, force: number } } = {}
   local function consider(from: Force)
      for _, part in from.parts do
         if part.arm == "guns" then
            continue
         end
         local middle = part_middle(part.ids)
         if middle == nil or (from ~= f and world.distance(middle, at) > reach) then
            continue
         end
         candidates[#candidates + 1] = {
            one = { part = part, from = from },
            far = world.distance(middle, at),
            horse = part.arm == "horse",
            force = part_force(part),
         }
      end
   end
   consider(f)
   if riders and riders.state ~= "engage" then
      consider(riders)
   end
   table.sort(candidates, function(a, b): boolean
      if a.horse ~= b.horse then
         return a.horse
      end
      return a.far < b.far
   end)
   local chosen: { Chosen } = {}
   local total, foot = 0, 0
   for _, candidate in candidates do
      if not candidate.horse and total >= wanted and foot >= wanted * PARTY_FOOT then
         break
      end
      chosen[#chosen + 1] = candidate.one
      total += candidate.force
      if not candidate.horse then
         foot += candidate.force
      end
   end
   if total < wanted or foot < wanted * PARTY_FOOT then
      return nil, total
   end
   return chosen, total
end

local function report_episode(
   kind: string,
   f: Force,
   fields: { [string]: string | number | boolean }
)
   fields.force = f.id
   fields.job = f.job
   fields.x = math.round(f.center.x)
   fields.z = math.round(f.center.z)
   c3.report(kind, fields)
end

-- A gun the storm goes for, as the team knows it now; nil once it is no
-- longer the enemy's.
local function enemy_gun(id: number): Point?
   local row = c3.seen.object(id)
   if row == nil or not row:hostile(1) then
      return nil
   end
   local at = row:position(1)
   return { x = at.x, z = at.z }
end

local function begin_storm(
   f: Force,
   guns: { Gun },
   chosen: { Chosen },
   strength: number,
   escorted: boolean,
   middle: Point,
   own: number
): Storm
   local storm: Storm = {
      parts = {},
      guns = {},
      strength = strength,
      battery = -math.huge,
      middle = middle,
      own = own,
   }
   for _, gun in guns do
      if not gun.tower then
         storm.guns[#storm.guns + 1] = gun.id
      end
   end
   -- Each part goes for the gun nearest it, the guns shared out first. Loose
   -- soldiers (the horse above all) split over the guns, so every gun has
   -- men on it at once: one part per gun took the guns one after another
   -- while the rest kept firing.
   local taken: { [number]: number } = {}
   local function nearest(from: Point): number
      local best, least = storm.guns[1], math.huge
      for _, gun in guns do
         if gun.tower then
            continue
         end
         local far = world.distance(from, gun) + (taken[gun.id] or 0) * 30
         if far < least then
            best, least = gun.id, far
         end
      end
      taken[best] = (taken[best] or 0) + 1
      return best
   end
   for _, one in chosen do
      local part = one.part
      -- Out of its force's parts this think too: the force orders what it
      -- built them from before the storm, and its charge took the party
      -- off to the fight, never sent to its gun again.
      local at = table.find(one.from.parts, part)
      if at then
         table.remove(one.from.parts, at)
      end
      local ids: { number } = {}
      for _, id in part.ids do
         if units.claim(TASK, "war", id) then
            ids[#ids + 1] = id
         end
      end
      local first = world.by_id[part.ids[1]]
      local squad = if first then first.squad_id else 0
      local groups = if squad == 0 then math.clamp(#ids // SPLIT_LEAST, 1, #storm.guns) else 1
      for group = 1, groups do
         local members: { number } = {}
         for index = group, #ids, groups do
            members[#members + 1] = ids[index]
         end
         local gun = nearest(part_middle(members) or f.center)
         storm.parts[#storm.parts + 1] = {
            ids = members,
            squad = squad,
            gun = gun,
            sent = nil,
            at = 0,
            near = nil,
            fighting = escorted,
            from = one.from,
         }
      end
   end
   return storm
end

-- The party's members back to the forces they came from: the squads and
-- loose soldiers it took, those that live.
local function end_storm(storm: Storm)
   for _, part in storm.parts do
      for _, id in part.ids do
         if units.owner(id) == TASK then
            units.release(id)
         end
      end
      local f = part.from
      if part.squad ~= 0 then
         f.squads[part.squad] = true
      else
         for _, id in part.ids do
            if world.by_id[id] and units.claim("force", "economy", id) then
               f.loose[id] = true
            end
         end
      end
   end
end

-- Own guns in reach of an enemy gun the team sees fire on it.
local function battery(f: Force, storm: Storm)
   if world.seconds - storm.battery < BATTERY_SECONDS then
      return
   end
   storm.battery = world.seconds
   for _, id in storm.guns do
      local row = c3.seen.object(id)
      if row == nil or not row:hostile(1) or not row:visible(1) then
         continue
      end
      local at = row:position(1)
      local shooters: { number } = {}
      for _, gun in world.guns do
         local owner = units.owner(gun.id)
         if owner ~= nil and owner ~= "force" then
            continue
         end
         local fact = world.fact(gun)
         if fact and world.distance(gun, { x = at.x, z = at.z }) <= fact.attack_range then
            shooters[#shooters + 1] = gun.id
         end
      end
      if #shooters > 0 then
         c3.command.attack { unit_ids = shooters, target_id = id }
      end
   end
end

-- Each part walks onto its gun, which it takes standing beside it unless
-- the gun's escort stands by it too; a part that stood there that long
-- without taking it fights for it. Returns whether any gun is left to take.
local function drive(f: Force, storm: Storm): boolean
   local now = world.seconds
   local left = false
   local remaining: { number } = {}
   for _, id in storm.guns do
      if enemy_gun(id) then
         remaining[#remaining + 1] = id
         left = true
      end
   end
   if not left then
      return false
   end
   for _, part in storm.parts do
      local alive: { number } = {}
      for _, id in part.ids do
         if world.by_id[id] and units.owner(id) == TASK then
            alive[#alive + 1] = id
         end
      end
      part.ids = alive
      if #alive == 0 then
         continue
      end
      local gun = enemy_gun(part.gun)
      if gun == nil then
         -- Its gun is taken or gone: the part goes for the nearest left.
         local middle = part_middle(alive) or f.center
         local best: number?, least = nil, math.huge
         for _, id in remaining do
            local at = enemy_gun(id)
            if at and world.distance(at, middle) < least then
               best, least = id, world.distance(at, middle)
            end
         end
         if best == nil then
            continue
         end
         part.gun, part.sent, part.near, part.fighting = best, nil, nil, false
         gun = enemy_gun(best)
      end
      if gun == nil then
         continue
      end
      -- A few walk onto the gun to take it; the rest wait a few steps off,
      -- not crowded on it under its fire. A part fighting for it goes in
      -- whole.
      local lead = if part.fighting
         then alive
         else table.move(alive, 1, math.min(#alive, CAPTORS), 1, {})
      local middle = part_middle(lead) or f.center
      if
         part.near == nil
         and world.distance(middle, gun) <= ON_GUN + c3.data.rules.capture_radius
      then
         part.near = now
      end
      local near = part.near
      local sent = part.sent
      if near and not part.fighting and now - near >= TAKE_SECONDS then
         -- Its escort keeps it from being taken: the part fights for it.
         part.fighting = true
         sent = nil
         lead = alive
      end
      -- Sent again as the gun moves, and now and then while it is not
      -- taken: a leader who fell is replaced.
      if
         sent == nil
         or world.distance(sent, gun) > RESEND
         or (not part.fighting and now - part.at >= RESEND_SECONDS)
      then
         c3.command.move {
            unit_ids = lead,
            to = vec.xz(gun.x, gun.z),
            attack_move = if part.fighting then true else nil,
         }
         if #lead < #alive then
            local rest = table.move(alive, #lead + 1, #alive, 1, {})
            local back = layout.toward(gun, part_middle(rest) or f.center)
            local wait =
               world.ground { x = gun.x + back.x * STAND_OFF, z = gun.z + back.z * STAND_OFF }
            c3.command.move { unit_ids = rest, to = vec.xz(wait.x, wait.z) }
         end
         part.sent = gun
         part.at = now
      end
   end
   battery(f, storm)
   return true
end

local function party_strength(storm: Storm): number
   local total = 0
   for _, part in storm.parts do
      for _, id in part.ids do
         local unit = world.by_id[id]
         if unit and units.owner(id) == TASK then
            total += intel.force(unit)
         end
      end
   end
   return total
end

-- A storm of the field guns among these, when they stand near the force
-- and where its men fell, and the force has a party that beats their
-- escort at the strike odds; nil otherwise.
local function try_storm(
   f: Force,
   riders: Force?,
   guns: { Gun },
   at: Point,
   count: number,
   light_only: boolean
): Episode?
   local field: { Gun } = {}
   local x, z, own, reach = 0, 0, 0, STORM_REACH
   for _, gun in guns do
      if not gun.tower then
         field[#field + 1] = gun
         x += gun.x
         z += gun.z
         own += gun.force
         reach = math.max(reach, gun.reach)
      end
   end
   if #field == 0 then
      return nil
   end
   local middle = { x = x / #field, z = z / #field }
   reach += MARGIN
   if world.distance(middle, at) > reach or world.distance(middle, f.center) > reach + f.spread then
      return nil
   end
   local escort = math.max(0, intel.near(middle, ESCORT_RADIUS) - own)
   if light_only and escort > LIGHT_ESCORT then
      return nil
   end
   local wanted = math.max(PARTY_LEAST, escort * levels.strike * PARTY_SAFETY)
   local chosen, strength = pick_party(f, riders, middle, reach + f.spread, wanted)
   if chosen == nil then
      return nil
   end
   local storm = begin_storm(f, field, chosen, strength, escort > LIGHT_ESCORT, middle, own)
   fire.charges += 1
   report_episode("fire-storm", f, {
      guns = #storm.guns,
      escort = math.round(escort),
      party = math.round(strength),
      parts = #storm.parts,
      lost = count,
      gx = math.round(middle.x),
      gz = math.round(middle.z),
   })
   -- The rest of the force waits out of their reach.
   local point = clear_of(f.center, nil, nil, nil, middle)
   local now = world.seconds
   return {
      kind = "storm",
      since = now,
      last_loss = now,
      point = point,
      facing = layout.toward(point, middle),
      storm = storm,
      from = nil,
      zone = at,
   }
end

-- A pullback out of the reach of the guns firing where the men fell, or
-- with none known, a step back towards home. from: the goal driven off,
-- and aim where it was; the attempt at it failed (strategy/memory).
local function pull_back(f: Force, at: Point, count: number, from: string?, aim: Point?): Episode
   local now = world.seconds
   local guns = firing_on(at)
   local point: Point
   local facing: Point
   if #guns > 0 then
      local gx, gz = 0, 0
      for _, gun in guns do
         gx += gun.x
         gz += gun.z
      end
      local middle = { x = gx / #guns, z = gz / #guns }
      point = clear_of(f.center, nil, nil, nil, middle)
      facing = layout.toward(point, middle)
   else
      local back = layout.toward(f.center, world.home)
      local step = math.min(BLIND_STEP, world.distance(f.center, world.home))
      local landed = world.ground(
         { x = f.center.x + back.x * step, z = f.center.z + back.z * step },
         world.landmass(f.center)
      )
      point = if not in_front(f.center, at) or in_front(landed, at) then landed else f.center
      facing = layout.toward(point, at)
   end
   fire.pullbacks += 1
   report_episode(
      "fire-pullback",
      f,
      { guns = #guns, lost = count, px = math.round(point.x), pz = math.round(point.z) }
   )
   memory.pulled_back(f, from, aim)
   return {
      kind = "pullback",
      since = now,
      last_loss = now,
      point = point,
      facing = facing,
      storm = nil,
      from = from,
      zone = at,
      aim = aim,
   }
end

function fire.release(f: Force)
   local episode = episodes[f.job]
   if episode and episode.storm then
      end_storm(episode.storm)
   end
   episodes[f.job] = nil
end

-- Starts an episode for a force that has just lost men to the guns.
local function begin(f: Force, riders: Force?, at: Point, count: number): Episode
   local goal = f.goal
   local from = if goal and goal.kind == "attack" then goal.key else nil
   local aim: Point? = if goal and from then { x = goal.x, z = goal.z } else nil
   local stormed = try_storm(f, riders, firing_on(at), at, count, false)
   if stormed then
      stormed.from, stormed.aim = from, aim
      return stormed
   end
   return pull_back(f, at, count, from, aim)
end

-- An attacking army with local superiority can cross a field battery's fire.
-- The longer loss window catches a steady bleed between volleys.
local function can_press(f: Force, at: Point): boolean
   local goal = f.goal
   if f.job ~= "main" or not goal or goal.kind ~= "attack" or f.state == "retreat" then
      return false
   end
   local losses = recent(f.job, ASSAULT_WINDOW)
   if losses >= math.max(TRIGGER, math.ceil(f.count * ASSAULT_LOSS_SHARE)) then
      return false
   end
   local battery = false
   for _, gun in firing_on(at) do
      if gun.tower then
         return false
      end
      battery = battery or gun.visible
   end
   if not battery then
      return false
   end
   local own, enemy = intel.forces(at, ASSAULT_REACH)
   local allies = if world.ally_count > 0 then sight.allied(at, ASSAULT_REACH) else 0
   return own > 0 and own + allies >= enemy * ASSAULT_ODDS
end

-- What a force losing men to the guns does instead of its goal, while it
-- does: nil when it is not under their fire. riders: horse near that may
-- join a storm. A force under fire in peace has none: no gun fires then.
function fire.directive(f: Force, riders: Force?): Goal?
   -- A force fighting for home while enemy soldiers come at it does not
   -- step back from the guns, but it still takes guns it can take: left
   -- alone they shelled it the whole fight, and only the storming party
   -- leaves the fight. A force at home that is only shelled, no soldiers
   -- coming at it, steps out of their reach as anywhere else: standing
   -- there it bled for nothing.
   -- A force already holding out of the guns' reach is judged by the
   -- home it holds for, not by that hold.
   local goal = f.goal
   local defending = force.defending_home(f, if goal and goal.disengage then nil else goal)
      and force.soldiers_coming(f)
   local now = world.seconds
   local episode: Episode? = episodes[f.job]
   if defending and episode and not episode.storm then
      fire.release(f)
      episode = nil
   end
   local count, at, latest = recent(f.job, WINDOW)
   if episode == nil then
      if f.count == 0 or now < strategy.peace_end then
         return nil
      end
      if count >= TRIGGER and at then
         if can_press(f, at) then
            return nil
         end
         episode = if defending
            then try_storm(f, riders, firing_on(at), at, count, false)
            else begin(f, riders, at, count)
      else
         -- Guns the team sees bring the force into their reach: taken
         -- before they kill, when the force can; else it keeps out of
         -- their reach by its points (fire.safe).
         local near: { Gun } = {}
         for _, gun in fire.guns do
            if
               gun.visible
               and not gun.tower
               and world.distance(gun, f.center) <= gun.reach + MARGIN + f.spread
            then
               near[#near + 1] = gun
            end
         end
         if #near > 0 then
            episode = try_storm(f, riders, near, f.center, 0, true)
         end
      end
      if episode == nil then
         return nil
      end
      episodes[f.job] = episode
   end
   assert(episode, "an episode was begun above")
   episode.last_loss = math.max(episode.last_loss, latest)
   local storm = episode.storm
   if storm then
      local strength = party_strength(storm)
      local going = drive(f, storm)
      -- An escort the party did not see when it set out, and does not beat
      -- at the odds it set out at, ends the storm.
      local escort = math.max(0, intel.near(storm.middle, ESCORT_RADIUS) - storm.own)
      local outmatched = escort * levels.strike * PARTY_SAFETY > strength
      if
         not going
         or outmatched
         or now - episode.since >= STORM_SECONDS
         or strength < storm.strength * (1 - STORM_LOSS)
      then
         end_storm(storm)
         c3.report("fire-storm-end", {
            force = f.id,
            job = f.job,
            seconds = math.round(now - episode.since),
            taken = not going,
            party = math.round(strength),
            escort = math.round(escort),
            captured = fire.captured,
         })
         episodes[f.job] = nil
         if not going or f.count == 0 or defending then
            return nil
         end
         -- Guns it could not take still stand: it does not storm them again
         -- at once, it steps out of their reach.
         episode = pull_back(f, episode.zone, count, episode.from, episode.aim)
         episodes[f.job] = episode
      end
   elseif now - episode.last_loss >= HOLD_SECONDS then
      local from = episode.from
      if from then
         memory.hold(from, SHUN_SECONDS)
      end
      episodes[f.job] = nil
      return nil
   elseif fire.covered(episode.point, 0) then
      -- A gun came on: the hold steps back again.
      episode.point = clear_of(episode.point, nil, nil, nil, episode.zone)
   end
   if f.count == 0 or defending then
      return nil
   end
   return {
      kind = "hold",
      key = "fire:" .. episode.kind,
      x = episode.point.x,
      z = episode.point.z,
      facing = episode.facing,
      disengage = true,
      why = if episode.kind == "storm"
         then "out of the guns' reach while they are stormed"
         else "out of the guns' reach",
   }
end

-- A line of the report each minute.
local reported = -1
function fire.report()
   local minute = math.floor(world.minutes)
   if minute == reported then
      return
   end
   reported = minute
   local storming = 0
   for _, episode in episodes do
      if episode.kind == "storm" then
         storming += 1
      end
   end
   c3.report("fire-state", {
      minute = minute,
      lost = fire.lost,
      lost_all = fire.lost_all,
      charges = fire.charges,
      pullbacks = fire.pullbacks,
      rally_moves = fire.rally_moves,
      captured = fire.captured,
      killed = fire.killed,
      guns = #fire.guns,
      storming = storming,
   })
end

function fire.draw()
   for _, gun in fire.guns do
      c3.draw {
         at = vec.xz(gun.x, gun.z),
         radius = gun.reach,
         color = if gun.visible then 0xff4020 else 0x803020,
      }
   end
   for _, episode in episodes do
      c3.draw {
         at = vec.xz(episode.point.x, episode.point.z),
         text = "fire: " .. episode.kind,
         color = 0xff8040,
      }
   end
end

force.in_fire = function(point: Point): boolean
   return fire.covered(point, 0)
end

-- The known guns and towers whose reach, and the margin, covers a point,
-- or ground scarred by unseen gunfire.
memory.guns_at = function(point: Point): number
   local count = 0
   for _, gun in fire.guns do
      local reach = gun.reach + MARGIN
      if (gun.x - point.x) ^ 2 + (gun.z - point.z) ^ 2 <= reach * reach then
         count += 1
      end
   end
   if count == 0 and beaten(point) then
      return 1
   end
   return count
end

return fire
