--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- An English village among beech groves in a plain summer valley, filmed
-- twice on the same rail from the same moment of its replay: first with
-- every live enhancement off, then with all of them on (light from shots,
-- contact shadows, swaying trees, wakes, the world past the map's edge, fog
-- clouds, rain and lightning), so the two shots compare the enhancements
-- alone. The village is staged live, then filmed from the match's replay,
-- so both shots see the same moments. Record it with -c3-record; played on its own, it films nothing.
local cinema = require "@lib/cinema"
local client = require "@engine/client"
local orders = require "@lib/orders"
local scenario = require "@engine/scenario"
local server = require "@engine/server"
local stage = require "@lib/stage"

-- The film's shots: how long each runs and what it shows.
local shots: { [string]: scenario.C3ScriptShot } = {
   plain = {
      name = "plain",
      seconds = 5.27,
      effects = {
         shot_light = false,
         contact_shadows = false,
         tree_sway = false,
         wakes = false,
         edge_world = false,
         fog_clouds = false,
         precipitation = false,
         lightning_flashes = false,
      },
   },
   enhanced = {
      name = "enhanced",
      seconds = 9.7,
      effects = {
         shot_light = true,
         contact_shadows = true,
         tree_sway = true,
         wakes = true,
         edge_world = true,
         fog_clouds = true,
         precipitation = true,
         lightning_flashes = true,
      },
   },
}

local v = vector.create

local function frames(count: number)
   for _ = 1, count do
      client.time.frame()
   end
end

local function clamp(t: number): number
   return math.clamp(t, 0, 1)
end

local function ease(t: number): number
   local f = clamp(t)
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
-- placing the camera on the rail. The rail counts sixty steps a second
-- whatever the video's rate, so a shot frames alike at any rate. The
-- camera settles for a few frames before the shot opens, and the shot
-- runs a little long, so its last frame is drawn before the cut.
local function shoot(name: string, start: number, move: (frame: number) -> ())
   if replaying then
      client.replay.seek(start)
      client.replay.speed(1)
   end
   cinema.start()
   move(0)
   frames(6)
   local shot = shots[name]
   local count = scenario.shot(shot)
   local scale = (shot.seconds :: number) * 60 / count
   if replaying then
      client.replay.pause(false)
   else
      server.time.speed(1)
      server.time.resume()
   end
   for i = 0, count + 5 do
      move(i * scale)
      client.time.frame()
   end
   if replaying then
      client.replay.pause(true)
   else
      server.time.pause()
   end
   scenario.cut()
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
   local building = stage.building(id, x, z, { slot = slot or 1 })
   frames(1)
   return building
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
      local a, r = random() * 6.28, math.sqrt(random()) * radius
      local u, w = x + r * math.cos(a), z + r * math.sin(a)
      -- A tree that does not fit among the houses is left out.
      if not server.terrain.water(v(u, 0, w)) then
         pcall(stage.scenery, trees[1 + i % 7], u, w)
      end
      if i % 5 == 0 then
         frames(1)
      end
   end
end

scenario.play {
   map = {
      generator = "classic",
      size = "normal",
      shape = "land",
      season = "summer",
      relief = "perfect-plain",
      mines = "poor",
      seed = "8142",
   },
   weather_seed = 4277,
   rules = {
      resources = "millions",
      cheats = "on",
      ["start-paused"] = "on",
   },
   countries = {
      { nation = "eng", team = 1, color = 0, name = "West" },
      { nation = "aus", team = 2, color = 1, name = "East" },
   },
}
server.time.pause()
stage.countries { "eng", "aus" }
client.screen.interface(false)
client.screen.fog(false)
client.screen.markers(false)
server.time.speed(1)
stage.clear_armies()
server.diplomacy.set(1, 2, true)
server.diplomacy.set(2, 1, true)
server.editing.environment(16.55, 3.8, 1.4, 13, 0)
for x = 100, 154, 9 do
   for z = 105, 154, 9 do
      clear(x, z, 7)
   end
end
house("auscen", 67, 58, 2)
stage.unit("peaaus", 61, 53, { slot = 2 })
house("engcen", 128, 140)
local mill = house("eurmil", 143, 133)
house("engbar", 116, 126)
for _, h in
   {
      { 112, 140 },
      { 117, 146 },
      { 123, 149 },
      { 131, 151 },
      { 135, 128 },
      { 138, 148 },
      { 149, 144 },
      { 148, 120 },
      { 137, 116 },
      { 122, 124 },
   }
do
   house("enghou", h[1], h[2])
end
for _, g in
   {
      { 114, 153, 4, 23 },
      { 118, 136, 3, 7 },
      { 128, 119, 4, 10 },
      { 149, 115, 4, 12 },
      { 154, 150, 3.8, 11 },
      { 120, 115, 5, 20 },
      { 105, 136, 7, 23 },
      { 143, 153, 4, 12 },
      { 127, 154, 3, 12 },
      { 137, 154, 3, 13 },
      { 154, 130, 3.7, 12 },
      { 155, 138, 3, 7 },
      { 151, 126, 3, 7 },
      { 137, 141, 2, 6 },
      { 117, 113, 5, 12 },
      { 110, 120, 5, 16 },
      { 106, 151, 6, 26 },
   }
do
   grove(g[1], g[2], g[3], g[4])
end
local men = stage.units("peaeng", 10, 121, 133, { columns = 5, spacing = 1.07 })
local horses = stage.units(
   "hussarhun",
   14,
   109,
   130,
   { country = "aus", columns = 3, facing = 85, spacing = 1.4 }
)
local farm = stage.units("peaeng", 9, 142, 129, { columns = 3, spacing = 1.15 })
cinema.start()
aim(137, 137, 68, 33, 45, 27, 0)
server.time.resume()
ready(2)
orders.gather(farm, mill)
orders.move(men, v(148, 0, 139))
orders.move(horses, v(145, 0, 147))
server.time.speed(2)
ready(30)

-- A slow pan across the village with a late, gentle tilt down.
local function pan(frame: number)
   local f = ease(frame / 1260)
   local tilt = ease((frame - 277) / 440)
   client.camera.set {
      x = 97.8 - 3.1 * f,
      z = 98.4 + 3.1 * f,
      height = 36.8 + 0.9 * f,
      heading = 45 - 2 * f,
      pitch = 33.2 + 4.6 * tilt,
      focal = focal(27),
   }
end

watch_replay()
shoot("plain", 4, pan)
shoot("enhanced", 4, pan)
return "done"
