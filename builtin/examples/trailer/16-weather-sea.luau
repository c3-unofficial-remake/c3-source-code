--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Five ships of the line and frigates put out among the islands, once under
-- a clear sky and once in a downpour, along the same camera rail, so the
-- two shots compare the weather and nothing else. The fleet sails live
-- once, then both shots film its replay from the same moment, each under a
-- sky of its own. Record it with -c3-record; played on
-- its own, it films nothing.
local cinema = require "@lib/cinema"
local client = require "@engine/client"
local orders = require "@lib/orders"
local scenario = require "@engine/scenario"
local server = require "@engine/server"
local stage = require "@lib/stage"

-- The film's shots: how long each runs and what it shows.
local shots: { [string]: scenario.C3ScriptShot } = {
   clear = {
      name = "clear",
      seconds = 12.17,
      effects = { precipitation = false, lightning_flashes = false },
   },
   rain = {
      name = "rain",
      seconds = 12.17,
      effects = { precipitation = true, lightning_flashes = false },
   },
}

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

-- Waits until seconds more of the match have passed.
local function ready(seconds: number)
   cinema.wait_until(function()
      return server.match.seconds() >= seconds
   end, 180, "the scene reaches its cue")
end

local function house(id: string, x: number, z: number, slot: number?): number
   local building = stage.building(id, x, z, { slot = slot or 1 })
   frames(1)
   return building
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

-- A town on each side keeps both countries in the match.
house("engcen", -91, -50)
house("auscen", 30, -6, 2)
stage.unit("peaeng", -86, -58)
stage.unit("peaaus", 35, -11, { slot = 2 })

-- The same late afternoon each time, only the clouds and the rain differ.
local skies = {
   clear = { clouds = 8, rain = 0 },
   rain = { clouds = 87, rain = 10 },
}

-- Whether the shots play from the replay; the map editor keeps its own
-- world and has none, so there they play on from the live match.
local replaying = false

-- Shows a sky: over the replay only what is drawn changes; live, the match's sky does.
local function weather(name: string)
   local sky = skies[name]
   if replaying then
      client.replay.sky {
         hour = 16.95,
         clouds = sky.clouds,
         precipitation = sky.rain,
         wind = v(0.28, 0, -0.09),
      }
   else
      server.editing.environment(16.95, 0.28, -0.09, sky.clouds, sky.rain)
   end
end
weather "clear"

local ships = {}
for i, p in { { -18, -85 }, { -3, -84 }, { -11, -97 }, { 6, -99 }, { -24, -70 } } do
   local kind = if i % 2 == 1 then "linearship18" else "frigate18"
   table.insert(ships, stage.unit(kind, p[1], p[2], { facing = 25 }))
end
stage.hold_fire(ships)
cinema.start()
aim(-11, -77, 61, 23, 110, 23, 3)
server.time.resume()
ready(2)
for i, course in { v(-2, 0, -53), v(16, 0, -51), v(2, 0, -66), v(22, 0, -68), v(-15, 0, -49) } do
   orders.move({ ships[i] }, course)
end
server.time.speed(2)
ready(27)
server.time.pause()
server.time.speed(1)

replaying = scenario.replay()
if replaying then
   client.replay.pause(true)
   client.replay.watch(0)
   client.replay.fog(false)
end
client.screen.interface(false)
client.screen.markers(false)

-- A slow rise and push along the fleet's course, at a fixed height over the sea.
local function rail(frame: number)
   local f = ease(frame / 700)
   aim(-9 + 6.8 * f, -78 + 9.2 * f, 59 + 3 * f, 27, 118, 25, 2.4)
end

for _, name in { "clear", "rain" } do
   if replaying then
      -- The shot opens with the fleet already under way.
      client.replay.seek(5)
      client.replay.speed(1)
   end
   cinema.start()
   rail(0)
   weather(name)
   frames(44)
   local count = scenario.shot(shots[name])
   if replaying then
      client.replay.pause(false)
   else
      server.time.resume()
   end
   -- One frame drawn a step, the rail counting 60 frames a second at any
   -- video rate; the shot runs a little long, so its last frame is drawn
   -- before the cut.
   local step = (shots[name].seconds :: number) * 60 / count
   for i = 0, count + 18 do
      rail(i * step)
      client.time.frame()
   end
   if replaying then
      client.replay.pause(true)
   else
      server.time.pause()
   end
   scenario.cut()
end
return "done"
