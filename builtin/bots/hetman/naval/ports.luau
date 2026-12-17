--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- A port district is small enough for one attack to close all its slipways.
-- The next yard first restores an independent district, then fills the
-- smaller batches. All locations come from the home builders' landmass.
local Enums = require "@lib/enums"
local vec = require "@lib/vec"
local world = require "@pkg/world"
local sea = require "@pkg/naval/sea"
type Point = world.Point
local ports = {}

local DISTRICT = 56
local SEARCH = 16
local BATCH = 2
local LOSS_MEMORY = 180
type Yard = { id: number, x: number, z: number }
type Loss = { x: number, z: number, at: number }
export type Saved = { yards: { Yard }, losses: { Loss } }
local watched: { Yard } = {}
local losses: { Loss } = {}

function ports.observe()
   local standing = world.standing(world.ROLE.port)
   if #standing == 0 and #watched == 0 and #losses == 0 then
      return
   end
   local live: { [number]: boolean } = {}
   for _, yard in standing do
      live[yard.id] = true
   end
   for i = #losses, 1, -1 do
      if world.seconds - losses[i].at >= LOSS_MEMORY then
         table.remove(losses, i)
      end
   end
   for _, yard in watched do
      if not live[yard.id] then
         losses[#losses + 1] = { x = yard.x, z = yard.z, at = world.seconds }
      end
   end
   table.clear(watched)
   for _, yard in standing do
      watched[#watched + 1] = { id = yard.id, x = yard.x, z = yard.z }
   end
end

function ports.save(): Saved?
   return if #watched > 0 or #losses > 0 then { yards = watched, losses = losses } else nil
end

function ports.load(saved: Saved?)
   watched = if saved then saved.yards else {}
   losses = if saved then saved.losses else {}
end

function ports.has_backup(yards: { world.Entity }): boolean
   for i, yard in yards do
      for j = i + 1, #yards do
         if world.distance(yard, yards[j]) >= DISTRICT then
            return true
         end
      end
   end
   return false
end

-- The site last found is kept a while: searched anew each think, the
-- site moved between shores of about one score, and each search weighs
-- every home shore with a route and placement queries.
local SITE_KEEP_SECONDS = 30
local kept_site: Point? = nil
local kept_at = -math.huge
local kept_ports = 0

function ports.site(definition: number, cooling: (Point) -> boolean): Point?
   local ports_now = world.count(world.ROLE.port)
   local kept = kept_site
   if
      kept
      and ports_now == kept_ports
      and world.seconds - kept_at < SITE_KEEP_SECONDS
      and not cooling(kept)
   then
      return kept
   end
   kept_site = nil
   local yards = world.standing(world.ROLE.port)
   local backup = #yards > 0 and not ports.has_backup(yards)
   local preferred = if #yards == 0 then sea.port_shore() else nil
   local rows = c3.map.shores { landmass = sea.landmass }
   type Candidate = { at: Point, water: number, id: number, score: number, recently_lost: boolean }
   local candidates: { Candidate } = {}
   for i = 1, rows.count do
      local water = rows:water(i)
      if not sea.useful_water[water] or rows:land_danger(i) > 0 or rows:water_danger(i) > 0 then
         continue
      end
      local at = rows:position(i)
      local point = { x = at.x, z = at.z }
      local walk = world.home_route(point)
      if not walk then
         continue
      end
      local nearby, nearest = 0, math.huge
      for _, yard in yards do
         local gap = world.distance(yard, point)
         nearest = math.min(nearest, gap)
         if gap < DISTRICT then
            nearby += 1
         end
      end
      if backup and nearest + SEARCH < DISTRICT then
         continue
      end
      local score = walk
      if preferred then
         score += world.distance(point, preferred) * 2
      end
      if nearby >= BATCH then
         score += DISTRICT * nearby
      elseif not backup and nearby > 0 then
         score -= DISTRICT
      end
      if backup and water ~= sea.water then
         score -= DISTRICT
      end
      local recently_lost = false
      for _, loss in losses do
         if world.distance(point, loss) < DISTRICT then
            recently_lost = true
            break
         end
      end
      table.insert(candidates, {
         at = point,
         water = water,
         id = rows:id(i),
         score = score,
         recently_lost = recently_lost,
      })
   end
   table.sort(candidates, function(a, b)
      if a.recently_lost ~= b.recently_lost then
         return not a.recently_lost
      end
      return a.score < b.score or a.score == b.score and a.id < b.id
   end)
   local tried: { Point } = {}
   for _, shore in candidates do
      local overlap = false
      for _, at in tried do
         if world.distance(at, shore.at) < SEARCH / 2 then
            overlap = true
            break
         end
      end
      if overlap then
         continue
      end
      table.insert(tried, shore.at)
      local at = vec.xz(shore.at.x, shore.at.z)
      local fits = c3.query.build_points {
         definition = definition,
         at = at,
         max_radius = SEARCH,
         landmass = sea.landmass,
         danger = 0,
         limit = 16,
      }
      if fits.count == 0 then
         continue
      end
      local route = c3.query.route(
         vec.xz(world.home.x, world.home.z),
         at,
         { medium = Enums.ObjectMedium.Land, danger_weight = 1 }
      )
      if not route.reachable or route.danger > 0 then
         continue
      end
      for j = 1, fits.count do
         local position = fits:position(j)
         local point = { x = position.x, z = position.z }
         if cooling(point) then
            continue
         end
         local clear = true
         if backup then
            for _, yard in yards do
               if world.distance(point, yard) < DISTRICT then
                  clear = false
                  break
               end
            end
         end
         if clear then
            c3.report(
               "port-district",
               { shore = shore.id, water = shore.water, backup = backup, x = point.x, z = point.z }
            )
            kept_site, kept_at, kept_ports = point, world.seconds, ports_now
            return point
         end
      end
   end
   return nil
end

return ports
