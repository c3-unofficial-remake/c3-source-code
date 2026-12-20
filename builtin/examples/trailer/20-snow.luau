--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- An English hamlet in a winter field: peasants walk to the town centre,
-- Hungarian hussars ride past and a pike square marches by, as the camera
-- drifts along the cottages. The same replay is filmed twice on the same
-- rail, once without and once with falling snow, so the two shots compare
-- the snowfall alone. The hamlet is staged live, then filmed from the
-- match's replay, so both shots see the same moments. Record it with
-- -c3-record; played on its own, it films nothing.
local cinema = require "@lib/cinema"
local client = require "@engine/client"
local orders = require "@lib/orders"
local scenario = require "@engine/scenario"
local server = require "@engine/server"
local stage = require "@lib/stage"

-- The film's shots: how long each runs and what it shows.
local shots: { [string]: scenario.C3ScriptShot } = {
   still = { name = "still", seconds = 6.1, effects = { precipitation = false } },
   snow = { name = "snow", seconds = 6.1, effects = { precipitation = true } },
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

-- Films the replay from start seconds, move placing the camera at each
-- frame by its sixtieth of a second into the shot, so the shot covers the
-- same stretch at any recording rate. The camera settles for a few frames
-- before the shot opens, and the shot runs a little long, so its last
-- frame is drawn before the cut.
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
   local scale = assert(shot.seconds) * 60 / count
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
      season = "winter",
      relief = "perfect-plain",
      mines = "poor",
      seed = "8142",
   },
   weather_seed = 4277,
   rules = { resources = "millions", cheats = "on", ["start-paused"] = "on" },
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
-- Allies: the riders only pass by.
server.diplomacy.set(1, 2, true)
server.diplomacy.set(2, 1, true)
-- Overcast with light snow, which the first shot turns off.
server.editing.environment(15.7, 0.32, 0.11, 60, 8)

for _, p in { { 18, -21, 17 }, { 35, -14, 18 }, { 50, -20, 15 }, { 60, -13, 15 }, { 66, 6, 15 } } do
   clear(p[1], p[2], p[3])
end
house("engcen", 48, -7)
house("enghou", 31, -15)
house("enghou", 29, -9)
grove(26, -15, 3.8, 11)
house("enghou", 41, -18)
house("enghou", 38, -7)
house("enghou", 22, -10)
house("enghou", 33, -4)
house("enghou", 18, -18)
house("enghou", 55, -14)
house("engbar", 64, -6)
house("enghou", 63, -22)
house("enghou", 61, -17)
grove(60, -22, 5, 14)
house("auscen", 94, 72, 2)
stage.unit("peaaus", 95, 69, { slot = 2 })
for _, g in
   {
      { 24, -6, 5, 16 },
      { 42, -9, 4, 9 },
      { 64, -34, 7, 27 },
      { 47, -18, 3, 7 },
      { 11, -22, 5, 19 },
      { 56, -1, 4, 14 },
      { 32, -31, 5, 13 },
      { 50, 3, 7, 26 },
      { 42, 9, 9, 35 },
      { 26, -3, 6, 22 },
      { 34, 3, 6, 22 },
      { 54, -18, 2, 4 },
      { 46, -14, 2, 4 },
      { 54, -33, 4, 11 },
      { 27, -34, 3, 6 },
      { 64, 3, 6, 25 },
   }
do
   grove(g[1], g[2], g[3], g[4])
end
local crew = stage.units("peaeng", 10, 21, -24, { columns = 5, spacing = 1.0 })
local riders = stage.units(
   "hussarhun",
   30,
   12,
   -30,
   { country = "aus", columns = 5, facing = 77, spacing = 1.3 }
)
local column =
   stage.squad("officer", "drummer", "pikeman", 72, 54, -34, { slot = 1, facing = 70 }, "SQUARE72")
cinema.start()
aim(25, -19, 62, 25, 30, 22, 0)
server.time.resume()
server.time.speed(5)
ready(24)
server.time.speed(1)
orders.move(crew, v(49, 0, -12))
orders.move(riders, v(62, 0, -27))
orders.move(column, v(71, 0, -18))
ready(39)

watch_replay()
for _, name in { "still", "snow" } do
   shoot(name, 29, function(i)
      local f = ease(i / 366)
      aim(31 + 3.1 * f, -21 - 0.85 * f, 40, 19, 10, 25, 1)
   end)
end
return "done"
