--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Four ferries take a regiment aboard, played through the real interface:
-- the ferries are selected, the pointer glides over the shore with Ctrl
-- held, and the shore preview shows where each ferry will moor before one
-- right click sends them all. As each ferry moors, the musketeers and
-- pikemen waiting on the bank board it. It shows the fleet landing order as
-- a player gives it, so the interface draws in this film. Record it with
-- -c3-record; played on its own, it films nothing.
local cinema = require "@lib/cinema"
local client = require "@engine/client"
local orders = require "@lib/orders"
local scenario = require "@engine/scenario"
local server = require "@engine/server"
local stage = require "@lib/stage"

local v = vector.create

local function frames(count: number)
   for _ = 1, count do
      client.time.frame()
   end
end

local function ease(t: number): number
   local f = math.clamp(t, 0, 1)
   return f * f * (3 - 2 * f)
end

-- A focal length that shows field degrees from the top of the view to
-- its bottom, at whatever size the view is drawn.
local function focal(field: number): number
   return client.camera.get().rows * 25.4 / (768 * math.tan(math.rad(field / 2)))
end

-- Aims the camera at a point distance back from it: on the ground, or
-- at the given height.
local function aim(
   x: number,
   z: number,
   distance: number,
   pitch: number,
   heading: number,
   field: number,
   ground: number?
)
   local yaw, down = math.rad(heading), math.rad(pitch)
   local back = distance * math.cos(down)
   client.camera.set {
      x = x - back * math.sin(yaw),
      z = z - back * math.cos(yaw),
      height = (ground or client.terrain.surface(v(x, 0, z))) + distance * math.sin(down),
      heading = heading,
      pitch = pitch,
      focal = focal(field),
   }
end

-- A pose as focus x, z, distance, pitch, heading, field and ground height.
type Pose = { number }

local function between(a: Pose, b: Pose, t: number)
   local f = ease(t)
   local function at(i: number): number
      return a[i] + f * (b[i] - a[i])
   end
   aim(at(1), at(2), at(3), at(4), at(5), at(6), at(7))
end

local function clear(x: number, z: number, radius: number)
   for i, id in server.editing.near(v(x, 0, z), radius) do
      if server.exists(id) then
         server.editing.remove(id)
      end
      if i % 10 == 0 then
         frames(1)
      end
   end
end

local function house(id: string, x: number, z: number, slot: number?): number
   local placed = stage.building(id, x, z, { slot = slot or 1 })
   frames(1)
   return placed
end

-- A fixed seed, so every recording plants the same trees.
local seed = 2479
local function random(): number
   seed = seed * 16807 % 2147483647
   return seed / 2147483647
end

local trees = { "oak1", "pine3", "leaftree2", "fir2", "burch1", "pine2", "oak2" }

local function grove(x: number, z: number, radius: number, count: number)
   for i = 1, count do
      local angle, distance = random() * 6.28, math.sqrt(random()) * radius
      local px, pz = x + distance * math.cos(angle), z + distance * math.sin(angle)
      -- A tree that does not fit among the houses is left out.
      if not server.terrain.water(v(px, 0, pz)) then
         pcall(stage.scenery, trees[1 + i % 7], px, pz)
      end
      if i % 5 == 0 then
         frames(1)
      end
   end
end

scenario.play {
   -- The HUD shows, so its language is the film's, not the player's.
   settings = { Locale = "en" },
   map = {
      generator = "classic",
      size = "normal",
      shape = "islands",
      relief = "low-mountains",
      mines = "poor",
      season = "summer",
      seed = "1393753992385309920",
   },
   weather_seed = 4277,
   rules = {
      resources = "millions",
      cheats = "on",
      ["start-paused"] = "on",
      ["squads-in-ships"] = "on",
      ["addon.fleet"] = "on",
   },
   countries = {
      { nation = "eng", team = 1, color = 0, name = "West" },
      { nation = "aus", team = 2, color = 1, name = "East" },
   },
}

server.time.pause()
stage.countries { "eng", "aus" }
cinema.interface(false)
client.screen.fog(false)
client.screen.markers(false)
server.time.speed(1)
stage.clear_armies()
server.diplomacy.set(1, 2, false)
server.diplomacy.set(2, 1, false)
server.editing.environment(16.85, 1.3, 0.8, 14, 0)

for _, spot in
   { { -59, -50, 17 }, { -58, -69, 17 }, { -76, -51, 14 }, { -76, -72, 14 }, { 30, -6, 16 } }
do
   clear(spot[1], spot[2], spot[3])
end
house("auscen", 30, -6, 2)
stage.unit("peaaus", 35, -11, { slot = 2 })
house("engcen", -77, -51)
house("eurmil", -73, -65)
house("engbar", -61, -76)
for _, h in
   {
      { -62, -40 },
      { -64, -47 },
      { -68, -53 },
      { -66, -58 },
      { -81, -64 },
      { -74, -75 },
      { -65, -69 },
      { -87, -62 },
   }
do
   -- A house that does not fit the village is left out.
   pcall(stage.building, "enghou", h[1], h[2])
   frames(1)
end
for _, g in
   {
      { -59, -42, 5, 12 },
      { -69, -49, 3, 7 },
      { -70, -73, 5, 17 },
      { -81, -57, 6, 14 },
      { -52, -77, 4, 12 },
      { -71, -42, 6, 23 },
      { -60, -70, 3, 8 },
   }
do
   grove(g[1], g[2], g[3], g[4])
end
local ferries = {}
local parties = {}
for i, p in { { -35, -55 }, { -34, -61 }, { -31, -66 }, { -28, -71 } } do
   table.insert(ferries, stage.unit("ferry", p[1], p[2], { facing = 276 }))
   local troops = stage.units(
      if i % 2 == 0 then "pikeman" else "musketeer",
      18,
      -52.8 - (i % 2),
      -53.4 - 5.45 * (i - 1),
      { columns = 6, spacing = 0.89, facing = 96 }
   )
   stage.hold_fire(troops)
   table.insert(parties, troops)
end
local function rail(t: number)
   between({ -42.3, -61.5, 71, 41, 257, 30, 0 }, { -43.4, -61.8, 55, 36, 255, 28, 0 }, t)
end
-- The roads through the scene: each the radius of the brush that
-- paints it and the points it runs through.
local roads: { { radius: number, points: { vector } } } = {
   { radius = 1.3, points = { v(-75, 0, -57), v(-60, 0, -58), v(-50, 0, -62) } },
   { radius = 1, points = { v(-74, 0, -74), v(-63, 0, -67), v(-61, 0, -55), v(-63, 0, -43) } },
}
for _, road in roads do
   server.terrain.road { tile = "ground1", radius = road.radius, points = road.points }
end
cinema.start()
cinema.interface(true)
-- Chat and the build menu would only cover the shore.
client.screen.part("build", false)
client.screen.markers(true)
rail(0)
server.time.resume()
cinema.wait_until(function()
   return server.match.seconds() >= 1.5 and client.unit(ferries[4]) ~= nil
end, 30, "the four ferries")
local fleet = client.sets.query { ids = ferries }
client.selection.set(fleet)
rail(0)
frames(14)

-- A point of the shore in view where all four ferries find a berth, so
-- the preview the player sees shows four landings.
local target: vector? = nil
for _, z in { -61, -60, -62, -63, -64, -59, -65, -58, -66, -55, -68 } do
   for n = 0, 16 do
      local p = v(-44.25 - n * 0.25, 0, z + 0.25)
      if not server.terrain.water(p) then
         local placements = client.landings(fleet, p)
         if placements and #placements == 4 then
            local moored = 0
            for _, landing in placements do
               if landing.moors then
                  moored += 1
               end
            end
            if moored == 4 then
               target = p
               break
            end
         end
      end
   end
   if target then
      break
   end
   frames(1)
end
local shore = assert(target, "the shore in view has four landing berths")
local prior: { [number]: number } = {}
for _, id in ferries do
   prior[id] = assert(server.components.UnitOrderRevision(id)).value
end
local screen = assert(client.camera.screen(shore, client.terrain.surface(shore)))
assert(
   screen.x > 0.08 and screen.x < 0.8 and screen.z > 0.12 and screen.z < 0.75,
   "the shore is in view"
)
local first = assert(client.camera.screen(assert(client.unit(ferries[2])).position, 0))
-- The hover once before the shot, so the preview's first showing stays
-- out of it.
server.time.pause()
client.input.hold "LeftCtrl"
client.input.pointer(screen, false, false)
frames(45)
client.input.lift "LeftCtrl"
client.input.pointer(first, false, false)
frames(14)
server.time.resume()
rail(0)
local seconds = 14
local count = scenario.shot { name = "ferry", seconds = seconds, panels = true }
-- The rail counts sixtieths of a second, so the shot covers the same
-- stretch at any recording rate; a beat fires once the rail passes it.
local scale = seconds * 60 / count
local passed: { [string]: boolean } = {}
local function reaches(beat: string, f: number, at: number): boolean
   if passed[beat] or f < at then
      return false
   end
   passed[beat] = true
   return true
end
local boarded: { [number]: boolean } = {}
-- A few frames past the shot's length, so its last frame is drawn before the cut.
for i = 0, math.ceil(856 / scale) do
   local f = i * scale
   if f < 146 then
      rail(0)
      if reaches("aim", f, 12) then
         screen = assert(client.camera.screen(shore, client.terrain.surface(shore)))
         first = assert(client.camera.screen(assert(client.unit(ferries[2])).position, 0))
      end
      if reaches("hold", f, 41) then
         client.input.hold "LeftCtrl"
      end
      client.input.pointer(
         first + (screen - first) * ease((f - 24) / 83),
         false,
         f >= 128 and f < 134
      )
      if reaches("lift", f, 142) then
         client.input.lift "LeftCtrl"
      end
   else
      if reaches("ordered", f, 146) then
         for _, id in ferries do
            assert(
               assert(server.components.UnitOrderRevision(id)).value ~= prior[id],
               "the click orders every ferry"
            )
         end
         server.time.speed(3.2)
      end
      rail((f - 155) / 580)
      if reaches("leave", f, 169) then
         -- The pointer leaves the view once the order is given.
         client.input.pointer(v(1, 0, 1), false, false)
      end
      for k, id in ferries do
         if not boarded[k] and stage.moored { id } then
            orders.board(parties[k], id)
            boarded[k] = true
         end
      end
      if reaches("slow", f, 725) then
         server.time.speed(1)
      end
   end
   frames(1)
end
scenario.cut()
-- Played live the frames run faster than the video's, so the last
-- boarders may still be on their way.
cinema.wait_until(function()
   return stage.aboard(ferries) >= 54
end, 60, "most of the regiment boards")
server.time.pause()
return "done"
