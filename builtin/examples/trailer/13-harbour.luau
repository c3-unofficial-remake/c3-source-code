--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- An English harbour town in the afternoon, close on the pier: a frigate
-- sails out of the dredged channel and a fishing boat follows, while
-- peasants work the mill's fields and walk the quay. It shows the port,
-- ships on shallow water and a lived-in town in one long, slow push along
-- the waterfront. Record it with -c3-record; played on
-- its own, it films nothing.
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

-- A focal length that shows field degrees from the top of the view to
-- its bottom, at whatever size the view is drawn.
local function focal(field: number): number
   return client.camera.get().rows * 25.4 / (768 * math.tan(math.rad(field / 2)))
end

local function ready(seconds: number, what: string)
   cinema.wait_until(function()
      return server.match.seconds() >= seconds
   end, 60, what)
end

-- A fixed seed, so every recording plants the same trees.
local seed = 19327
local function random(): number
   seed = seed * 16807 % 2147483647
   return seed / 2147483647
end

local trees = {
   "oak1",
   "oak2",
   "leaftree2",
   "pine1",
   "burch1",
   "pine3",
   "spruce1",
   "fir2",
   "pine4",
   "pine1",
   "oak3",
}

local function grove(x: number, z: number, radius: number, count: number)
   for index = 1, count do
      local angle = random() * math.pi * 2
      local distance = math.sqrt(random()) * radius
      local px = x + math.cos(angle) * distance
      local pz = z + math.sin(angle) * distance
      -- A tree that does not fit among the houses is left out.
      if not server.terrain.water(v(px, 0, pz)) then
         pcall(stage.scenery, trees[if index % #trees == 0 then #trees else index % #trees], px, pz)
      end
      if index % 8 == 0 then
         frames(1)
      end
   end
end

local function building(name: string, x: number, z: number, slot: number?): number
   local id = stage.building(name, x, z, { slot = slot })
   frames(1)
   return id
end

scenario.play {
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
      ["addon.fleet"] = "on",
   },
   countries = {
      { nation = "eng", team = 1, color = 0, name = "Harbour" },
      { nation = "aus", team = 2, color = 1, name = "Headland" },
   },
}

server.time.pause()
stage.countries { "eng", "aus" }
cinema.interface(false)
client.screen.fog(false)
client.screen.markers(false)
server.time.speed(1)
stage.clear_armies()
building("auscen", 30, -6, 2)
stage.unit("peaaus", 28, -9, { slot = 2 })
for x = -87, -27, 12 do
   for z = -100, -49, 12 do
      stage.clear(x, z, 9.5)
      frames(1)
   end
end
server.diplomacy.set(1, 2, false)
server.diplomacy.set(2, 1, false)
server.editing.environment(16.6, 1.05, 0.42, 14, 0)

stage.along("eurpor", -42, -99, -42, -79, { facing = 180 })
-- Deepens only the short approach between the generator's channel and
-- the pier, so the frigate and the fishing boat sail out of it.
for _, p in
   {
      { -42, -97, 7.3 },
      { -43, -94, 7.0 },
      { -44, -92, 6.8 },
      { -41, -92, 6 },
      { -44, -90, 5.4 },
      { -42, -90, 5.2 },
      { -43, -88.8, 4.35 },
   }
do
   server.terrain.brush {
      mode = server.enums.TerrainBrushMode.Water,
      x = p[1],
      z = p[2],
      radius = p[3],
      amount = 100,
      level = -1.12,
   }
   frames(1)
end
local hall = building("engcen", -56, -70)
local mill = building("eurmil", -67, -84)
building("engbla", -49, -79)
building("engaca", -71, -63)
building("eurtow", -33, -84)
local function row(points: { { number } })
   for _, p in points do
      building("enghou", p[1], p[2])
   end
end
row { { -53, -85 }, { -58, -82 }, { -62, -75 }, { -65, -69 } }
row { { -37, -79 }, { -40, -74 }, { -46, -67 }, { -50, -61 } }
row { { -62, -60 }, { -57, -54 }, { -48, -54 }, { -75, -75 }, { -78, -82 } }
-- Supplies at the jetty and a cart by the smithy.
stage.scenery("barrel1", -45, -86)
stage.scenery("barrel2", -46, -86)
stage.scenery("cart1", -46, -84)
stage.scenery("cart2", -53, -77)
stage.scenery("hay", -62, -82)
for _, g in
   {
      { -59, -109, 6.3, 25 },
      { -64, -105, 6, 17 },
      { -60, -100, 4, 9 },
      { -56, -103, 2.4, 4 },
      { -54, -114, 7, 23 },
      { -76, -30, 10, 37 },
      { -86, -32, 7, 29 },
      { -95, -43, 12, 60 },
      { -80, -35, 12, 52 },
      { -70, -31, 10, 46 },
      { -45, -34, 5, 21 },
      { -42, -23, 6, 23 },
      { -50, -26, 5, 14 },
      { -65, -43, 6, 17 },
      { -67, -36, 3, 6 },
      { -56, -81, 1.8, 4 },
      { -39, -76, 1.8, 3 },
      { -52, -71, 1.8, 3 },
      { -56, -64, 2, 4 },
      { -61, -48, 9, 38 },
      { -42, -57, 6, 16 },
      { -76, -51, 9, 39 },
      { -87, -71, 10, 39 },
      { -75, -95, 6, 19 },
      { -63, -98, 3, 6 },
      { -55, -91, 2, 3 },
      { -80, -89, 4, 8 },
      { -81, -63, 6, 24 },
      { -31, -76, 4, 12 },
      { -38, -68, 3, 9 },
      { -53, -61, 2.4, 6 },
      { -67, -74, 2.4, 6 },
      { -61, -66, 2.5, 5 },
      { -78, -56, 6, 18 },
      { -51, -46, 5.5, 15 },
      { -83, -100, 9, 28 },
   }
do
   grove(g[1], g[2], g[3], g[4])
end
local farmers = stage.units("peaeng", 18, -70, -88, { columns = 6, spacing = 1.1 })
local team = stage.units("peaeng", 7, -46, -71, { columns = 3, spacing = 1.05 })
local crew = stage.units("peaeng", 5, -42, -85, { columns = 2, spacing = 1 })
local escort = stage.unit("frigate18", -41, -106, { facing = 90 })
-- The roads through the scene: each the radius of the brush that
-- paints it and the points it runs through.
local roads: { { radius: number, points: { vector } } } = {
   {
      radius = 1.65,
      points = {
         v(-42, 0, -89),
         v(-43, 0, -83),
         v(-43, 0, -79),
         v(-47, 0, -74),
         v(-51, 0, -72),
         v(-58, 0, -64),
         v(-60, 0, -56),
      },
   },
   {
      radius = 1.18,
      points = { v(-43, 0, -82), v(-49, 0, -83), v(-55, 0, -78), v(-61, 0, -78), v(-66, 0, -81) },
   },
   { radius = 1.1, points = { v(-48, 0, -74), v(-56, 0, -75), v(-64, 0, -72), v(-70, 0, -68) } },
   { radius = 1.05, points = { v(-43, 0, -81), v(-36, 0, -84), v(-33, 0, -84) } },
   { radius = 1.05, points = { v(-51, 0, -72), v(-47, 0, -68), v(-42, 0, -66) } },
}
for _, road in roads do
   server.terrain.road { tile = "ground1", radius = road.radius, points = road.points }
end
cinema.start()

-- The camera's rail over progress t: it eases in after the first
-- twentieth and settles before the end.
local function rail(t: number)
   local f = math.clamp((t - 0.05) / 0.9, 0, 1)
   f = f * f * (3 - 2 * f)
   local heading, pitch, distance = -15, 23.6, 75
   local back = distance * math.cos(math.rad(pitch))
   client.camera.set {
      x = -44.6 + 4.25 * f - back * math.sin(math.rad(heading)),
      z = -89.5 + 1.15 * f - back * math.cos(math.rad(heading)),
      height = distance * math.sin(math.rad(pitch)) + 1.2,
      heading = heading,
      pitch = pitch,
      focal = focal(24),
   }
end

rail(0)
server.time.speed(3)
server.time.resume()
ready(1, "the settlement")
orders.gather(farmers, mill)
orders.produce(hall, "eng/peaeng", 6)
ready(12, "the morning")
orders.move({ escort }, v(-12, 0, -106))
orders.move(team, v(-38, 0, -85))
ready(17, "the shift")
server.time.pause()
server.time.speed(1)
local boat = stage.unit("fishboat", -43, -94, { facing = 185 })
orders.move({ boat }, v(-44, 0, -106))
orders.move(crew, v(-59, 0, -75))

-- Both hulls keep to water deep enough for them, so neither runs
-- aground in view.
local function afloat()
   local ship = assert(client.unit(escort)).position
   local shallowest = -10
   for x = -7, 7 do
      for z = -2, 2 do
         shallowest = math.max(shallowest, server.terrain.height(v(ship.x + x, 0, ship.z + z)))
      end
   end
   local small = assert(client.unit(boat)).position
   assert(
      shallowest < -0.98 and server.terrain.height(small) < -0.85,
      "the boats keep to deep water"
   )
end

server.time.resume()
ready(17.5, "the departure")
server.time.pause()
frames(14)
local count = scenario.shot { name = "harbour", seconds = 8 }
server.time.resume()
-- A few frames past the shot's length, so its last frame is drawn before the cut.
for i = 0, count + 10 do
   rail(i / count)
   afloat()
   frames(1)
end
server.time.pause()
scenario.cut()
return "done"
