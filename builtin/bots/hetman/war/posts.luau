--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

local Enums = require "@lib/enums"
local world = require "@pkg/world"
local units = require "@pkg/units"
local intel = require "@pkg/war/intel"
local orders = require "@pkg/war/orders"
local detachment = require "@pkg/war/detachment"
local claims = require "@pkg/economy/claims"
local strategy = require "@pkg/war/strategy"
local opening = require "@pkg/opening"
local walls = require "@pkg/economy/walls"
type Entity = world.Entity
type Point = world.Point

type Post = {
   x: number,
   z: number,
   mine: number?,
   deposit: number?,
   gap: boolean?,
   soldier: number?,
   ordered: number?,
}
export type Saved = { Post }
local posts = {}
local stations: Saved = {}
local looked = -math.huge
local strip = 0
local last_ordinary = -math.huge
local unseen_gap: { [number]: boolean } = {}
local LOOK_SECONDS = 4
local SAMPLES = 192
local NEW_PER_LOOK = 6
local RECRUITS_PER_LANDMASS = 64
local MINE_ROLES = { world.ROLE.gold_mine, world.ROLE.iron_mine, world.ROLE.coal_mine }
-- The most of the soldiers posts take: in peace, at war, and under the
-- pressure plan, whose few early soldiers go out with the army, or where
-- no enemy starts on the home landmass, whose army sails at peace's end.
local PEACE_SHARE = 0.75
local WAR_SHARE = 0.5
local PRESSURE_SHARE = 0.3

-- With a hidden start the opposite corner of our start through the map
-- centre is a boundary estimate. Learning an enemy start replaces it.
local function controlled(point: Point): (boolean, number)
   -- The relief has yielded a threatened approach. Keep eyes behind its
   -- line until it can return; guards assigned directly to mines stay.
   if detachment.in_front_of_fallback(point) then
      return false, 0
   end
   if #world.enemy_starts > 0 then
      local ours, margin = intel.home_half(point)
      if ours then
         return true, margin
      end
      margin += world.distance(point, world.home) - world.reach(point)
      return margin > 0, margin
   end
   local map = c3.map
   local opposite = {
      x = 2 * map.origin.x + map.columns * map.cell_size - world.home.x,
      z = 2 * map.origin.z + map.rows * map.cell_size - world.home.z,
   }
   local margin = world.distance(point, opposite) - world.reach(point)
   return margin >= 0, margin
end

local function watch(soldier: Entity, post: Post)
   if post.deposit then
      local target = claims.watch_at(post)
      if target then
         target.assigned = (target.assigned or 0) + 1
      end
   end
   local last = post.ordered
   if last and world.seconds - last < LOOK_SECONDS * 2 then
      return
   end
   if post.mine then
      local order = soldier.order
      if
         order
         and (
            order.kind == Enums.UnitOrderKind.Guard and order.target_id == post.mine
            or order.kind == Enums.UnitOrderKind.Attack
         )
      then
         return
      end
      c3.command.combat {
         kind = Enums.CombatEntityCommandKind.Guard,
         target_id = post.mine,
         unit_ids = { soldier.id },
      }
   else
      local destination: Point = post
      if post.deposit then
         -- A pikeman on the empty deposit blocks the mine's footprint.
         local dx, dz = world.home.x - post.x, world.home.z - post.z
         local distance = world.distance(post, world.home)
         if distance == 0 then
            dx, dz, distance = 1, 0, 1
         end
         local reach = (c3.data.rules.protection_radius + c3.data.rules.capture_radius) / 2
         destination = world.ground(
            { x = post.x + dx * reach / distance, z = post.z + dz * reach / distance },
            world.landmass(post)
         )
      end
      -- A soldier on the wall's line keeps its cells from being laid.
      destination = walls.off_wall(destination)
      if world.distance(soldier, destination) <= c3.map.cell_size / 2 then
         -- A new post can take a soldier whose current order would carry it away.
         if last or soldier.order == nil then
            return
         end
      elseif last and soldier.order and soldier.order.kind == Enums.UnitOrderKind.Move then
         return
      end
      orders.move({ soldier.id }, destination, true)
   end
   post.ordered = world.seconds
end

-- A new post can only draw from the forces on its own landmass. Bound the
-- nearest-soldier searches even when the field army has thousands of men.
local function personnel(definition: string): ({ [number]: Entity }, { [number]: { Entity } })
   local stationed: { [number]: Entity } = {}
   local reserves: { [number]: { Entity } } = {}
   for _, soldier in world.soldiers do
      if soldier.definition ~= definition or soldier.squad_id ~= 0 then
         continue
      end
      local task = units.owner(soldier.id)
      if task == "post" then
         stationed[soldier.id] = soldier
      elseif task == nil or task == "force" then
         if soldier.order and soldier.order.kind == Enums.UnitOrderKind.Attack then
            continue
         end
         local land = world.landmass(soldier)
         local list = reserves[land]
         if list == nil then
            list = {}
            reserves[land] = list
         end
         if #list < RECRUITS_PER_LANDMASS then
            table.insert(list, soldier)
         end
      end
   end
   return stationed, reserves
end

local function staff(post: Post, reserves: { [number]: { Entity } }): boolean
   local land = world.landmass(post)
   local recruits = reserves[land]
   if recruits == nil then
      return false
   end
   local best, least = 1, math.huge
   for i, soldier in recruits do
      local far = world.distance(soldier, post)
      if far < least then
         best, least = i, far
      end
   end
   local soldier = recruits[best]
   recruits[best] = recruits[#recruits]
   table.remove(recruits)
   if #recruits == 0 then
      reserves[land] = nil
   end
   if units.owner(soldier.id) == "force" then
      units.release(soldier.id)
   end
   units.claim("post", "war", soldier.id)
   post.soldier, post.ordered = soldier.id, nil
   watch(soldier, post)
   return true
end

local was_revealed = false

function posts.think(reserve_scout: boolean)
   local revealed = world.revealed
   if revealed and not was_revealed then
      for i = #stations, 1, -1 do
         local post = stations[i]
         if post.mine or post.deposit then
            continue
         end
         if post.soldier and units.owner(post.soldier) == "post" then
            units.release(post.soldier)
         end
         table.remove(stations, i)
      end
      table.clear(unseen_gap)
   end
   was_revealed = revealed
   if world.seconds - looked < LOOK_SECONDS then
      return
   end
   looked = world.seconds
   -- Tell the next deposit survey how many soldiers this pass could send,
   -- including guards still on the way and deposits with no recruits.
   for _, target in claims.watches do
      target.assigned = 0
   end
   local role = world.ROLE.pikeman
   if world.of_role[role] == nil then
      role = world.ROLE.musketeer
   end
   local definition = world.of_role[role]
   local guard = world.fact_of(definition)
   if
      definition == nil
      or not guard
      or guard.capturable
      or not c3.data.definitions[definition].object.capture.protects
   then
      return
   end
   local stationed, reserves = personnel(definition)

   if next(reserves) == nil and #stations == 0 then
      return
   end
   local mines: { [number]: Entity } = {}
   local home_land = world.landmass(world.home)
   local lands = { [home_land] = true }
   for _, center in world.standing(world.ROLE.center) do
      lands[world.landmass(center)] = true
   end
   for _, mine_role in MINE_ROLES do
      for _, list in { world.standing(mine_role), world.unfinished(mine_role) } do
         for _, mine in list do
            mines[mine.id] = mine
            lands[world.landmass(mine)] = true
         end
      end
   end
   local map = c3.map
   local spacing = 4 * map.cell_size
   local sight = guard.sight_radius
   local ordinary = math.max(spacing, math.sqrt(3) * sight)
   local size = map.columns * map.cell_size
   local buckets: { [number]: { Post } } = {}
   local stride = math.ceil(size / ordinary) + 2
   local function bucket(point: Point): number
      return math.floor((point.z - map.origin.z) / ordinary) * stride
         + math.floor((point.x - map.origin.x) / ordinary)
   end
   local function index(post: Post)
      local key = bucket(post)
      local list = buckets[key] or {}
      table.insert(list, post)
      buckets[key] = list
   end
   local function covered(point: Point, radius: number): boolean
      local cell = bucket(point)
      for row = -1, 1 do
         for col = -1, 1 do
            local list = buckets[cell + row * stride + col]
            if list then
               for _, post in list do
                  if world.distance(post, point) < radius then
                     return true
                  end
               end
            end
         end
      end
      return false
   end
   local watched_mines: { [number]: number } = {}
   local hosts: { [number]: number } = {}
   for id, mine in mines do
      local target = claims.watch_at(mine)
      if target then
         watched_mines[id], hosts[target.id] = target.id, id
      end
   end
   local deposit_posts: { [number]: number } = {}
   local mine_posts: { [number]: boolean } = {}
   local occupied = 0
   for i = #stations, 1, -1 do
      local post = stations[i]
      local id = post.soldier
      local soldier = if id then stationed[id] else nil
      local target = if post.deposit or post.mine then claims.watch_at(post) else nil
      local surplus = target and (deposit_posts[target.id] or 0) >= target.guards
      if
         surplus
         or not target
            and (post.deposit or (if post.mine
               then mines[post.mine] == nil
               else not lands[world.landmass(post)] or not controlled(post)))
      then
         if id and units.owner(id) == "post" then
            units.release(id)
         end
         table.remove(stations, i)
         continue
      end
      if target then
         post.deposit = target.id
         local host = hosts[target.id]
         if post.mine ~= host then
            post.mine, post.ordered = host, nil
         end
         deposit_posts[target.id] = (deposit_posts[target.id] or 0) + 1
      end
      if soldier then
         occupied += 1
         watch(soldier, post)
      else
         if id and units.owner(id) == "post" then
            units.release(id)
         end
         post.soldier, post.ordered = nil, nil
      end
      if post.mine then
         mine_posts[post.mine] = true
      end
      index(post)
   end
   if next(reserves) == nil then
      return
   end
   local share = if opening.apart or strategy.plan == "pressure" and not world.economy.peace
      then PRESSURE_SHARE
      elseif world.economy.peace then PEACE_SHARE
      else WAR_SHARE
   local room = math.max(1, math.ceil(#world.soldiers * share)) - occupied
   local budget = math.min(room, NEW_PER_LOOK)
   if budget <= 0 then
      return
   end
   -- Replacements inherit the same ground; an explored cell still needs eyes.
   for _, post in stations do
      if not post.soldier and staff(post, reserves) then
         budget -= 1
      end
      if budget == 0 or next(reserves) == nil then
         return
      end
   end
   -- Replacing a guard keeps its post covered. A new post can wait for
   -- the first scout to leave from home.
   local recruits = reserves[home_land]
   if not revealed and reserve_scout and not guard.mounted and recruits then
      if #recruits == 1 then
         reserves[home_land] = nil
      else
         table.remove(recruits)
      end
      if next(reserves) == nil then
         return
      end
   end

   type Site = {
      x: number,
      z: number,
      priority: number,
      distance: number,
      mine: number?,
      deposit: number?,
      separation: number?,
      gap: boolean?,
      ordinary: boolean?,
   }
   local sites: { Site } = {}
   for id, mine in mines do
      if not watched_mines[id] and not mine_posts[id] then
         table.insert(sites, {
            x = mine.x,
            z = mine.z,
            mine = id,
            distance = world.distance(mine, world.home),
            priority = 1,
         })
      end
   end
   -- A guard can reach a lost deposit before the replacement building exists.
   for _, watch in claims.watches do
      local id = watch.id
      local missing = watch.guards - (deposit_posts[id] or 0)
      for _ = 1, math.min(budget, missing) do
         table.insert(sites, {
            x = watch.x,
            z = watch.z,
            mine = hosts[id],
            deposit = id,
            distance = world.distance(watch, world.home),
            priority = 1,
         })
      end
   end
   local peace = world.economy.peace
   if not revealed then
      local function offer(point: Point, priority: number, separation: number, gap: boolean?)
         if covered(point, separation) then
            return
         end
         if world.landmass(point) == home_land and world.home_route(point) == nil then
            return
         end
         local ours, margin = controlled(point)
         if not ours then
            return
         end
         local ordinary_site = priority == 3
         if not gap and margin < spacing * 1.5 then
            priority = math.min(priority, 2)
         end
         table.insert(sites, {
            x = point.x,
            z = point.z,
            priority = priority,
            distance = world.distance(point, world.home),
            separation = separation,
            gap = gap,
            ordinary = ordinary_site,
         })
      end
      local chokes = map.chokes()
      for j = 1, math.min(24, chokes.count) do
         local i = (strip * 24 + j - 1) % chokes.count + 1
         if not lands[chokes:landmass(i)] then
            continue
         end
         local at = chokes:position(i)
         offer({ x = at.x, z = at.z }, 2, spacing)
      end
      local visible = c3.query.layer "visible"
      local danger = c3.query.layer "danger_land"
      local cells = map.columns * map.rows
      local strips = math.max(1, math.ceil(cells / SAMPLES))
      -- In peace, fill persistent holes while the ordinary posts spread.
      -- In battle, let the ordinary net settle before taking another fighter.
      local fill = peace or world.seconds - last_ordinary >= strips * LOOK_SECONDS
      for cell = strip % strips, cells - 1, strips do
         if
            buffer.readu8(map.cells, cell) ~= 0
            or not lands[buffer.readi32(map.regions, cell * 4)]
            or buffer.readf32(danger, cell * 4) > 0
         then
            unseen_gap[cell] = nil
            continue
         end
         if buffer.readu8(visible, cell) ~= 0 then
            -- Passing workers and troops cannot keep this cell visible.
            if not peace then
               unseen_gap[cell] = nil
            end
            continue
         end
         local point = {
            x = map.origin.x + (cell % map.columns + 0.5) * map.cell_size,
            z = map.origin.z + (cell // map.columns + 0.5) * map.cell_size,
         }
         if not covered(point, ordinary) then
            unseen_gap[cell] = nil
            offer(point, 3, ordinary)
         elseif not covered(point, sight) then
            if fill and unseen_gap[cell] then
               offer(point, 4, sight, true)
            end
            unseen_gap[cell] = true
         else
            unseen_gap[cell] = nil
         end
      end
      strip += 1
   end
   table.sort(sites, function(a, b)
      if a.priority ~= b.priority then
         return a.priority < b.priority
      end
      if a.distance ~= b.distance then
         return a.distance < b.distance
      end
      if a.x ~= b.x then
         return a.x < b.x
      end
      return a.z < b.z
   end)
   for _, site in sites do
      if site.separation and covered(site, site.separation) then
         continue
      end
      if site.gap and not peace and last_ordinary == world.seconds then
         continue
      end
      local post: Post =
         { x = site.x, z = site.z, mine = site.mine, deposit = site.deposit, gap = site.gap }
      if staff(post, reserves) then
         budget -= 1
         if site.ordinary then
            last_ordinary = world.seconds
         end
         index(post)
         table.insert(stations, post)
      end
      if budget == 0 or next(reserves) == nil then
         break
      end
   end
end

function posts.save(): Saved
   return stations
end

function posts.load(saved: Saved)
   stations = saved
   was_revealed = false
   for _, post in stations do
      if post.soldier then
         units.claim("post", "war", post.soldier)
      end
      post.ordered = nil
   end
end

return posts
