--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- A frigate under sail among the islands, seen from astern, twice: the same
-- stretch of the same replay without and then with the wake enhancement, so
-- the two shots compare the water behind the hull and nothing else. Record
-- it with -c3-record; played on its own, it films
-- nothing.
local cinema = require "@lib/cinema"
local client = require "@engine/client"
local orders = require "@lib/orders"
local scenario = require "@engine/scenario"
local server = require "@engine/server"
local stage = require "@lib/stage"

-- The film's shots: how long each runs and what it shows.
local shots: { [string]: scenario.C3ScriptShot } = {
   wakeOff = { name = "wakeOff", seconds = 5.95, effects = { wakes = false } },
   wakeOn = { name = "wakeOn", seconds = 5.95, effects = { wakes = true } },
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

local function ready(seconds: number)
   cinema.wait_until(function()
      return server.match.seconds() >= seconds
   end, 180, "the scene reaches its cue")
end

-- Whether the shots play from the replay; the map editor keeps its own
-- world and has none, so there they play on from the live match.
local replaying = false

-- Takes the replay of what was staged, paused at its start, as everyone sees it.
local function watch_replay()
   server.time.pause()
   replaying = scenario.replay()
   if replaying then
      client.replay.pause(true)
      client.replay.watch(0)
      client.replay.fog(false)
   end
   client.screen.interface(false)
   client.screen.markers(false)
   cinema.start()
end

-- Films the replay from start seconds for the shot's length, move
-- placing the camera at each frame from 0 to 1 over the frames the shot
-- runs at the video's rate. The camera settles for a few
-- frames before the shot opens, and the shot runs a little long, so
-- its last frame is drawn before the cut.
local function shoot(name: string, start: number, move: (t: number) -> ())
   if replaying then
      client.replay.seek(start)
      client.replay.speed(1)
   end
   cinema.start()
   move(0)
   frames(6)
   local count = scenario.shot(shots[name])
   if replaying then
      client.replay.pause(false)
   else
      server.time.speed(1)
      server.time.resume()
   end
   for i = 0, count + 5 do
      move(math.clamp(i / count, 0, 1))
      client.time.frame()
   end
   if replaying then
      client.replay.pause(true)
   else
      server.time.pause()
   end
   scenario.cut()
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
server.editing.environment(16, 3.8, 1.7, 14, 0)

-- A town on each side keeps both countries in the match.
house("engcen", -91, -50)
house("auscen", 30, -6, 2)
stage.unit("peaeng", -86, -58)
stage.unit("peaaus", 35, -11, { slot = 2 })
local hero = stage.unit("frigate18", -12, -81, { facing = 25 })
stage.hold_fire { hero }
cinema.start()
aim(-27, -108, 45, 24, 71, 22, 0)
server.time.resume()
ready(2)
orders.move({ hero }, v(15, 0, -39))
server.time.speed(2)
ready(27)

watch_replay()
-- Rides astern of the frigate, easing back a little as it sails.
local function astern(t: number)
   local at = assert(client.unit(hero)).position
   aim(at.x - 3.1, at.z - 3.4, 39 + 1.8 * ease(t), 37, 107, 22, 2.8)
end
for _, name in { "wakeOff", "wakeOn" } do
   shoot(name, 8, astern)
end
return "done"
