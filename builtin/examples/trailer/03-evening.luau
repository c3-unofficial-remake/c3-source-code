--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- English musketeers, pikemen and two guns face a line of janissaries
-- across a clearing in the pines, and the volleys go off as the sun sets:
-- the camera sinks from above the English ranks to their eye level while
-- the afternoon turns to evening, and a volley plays slowed down. The
-- battle plays live first, then the shot films its replay under a sky the
-- script turns from afternoon to dusk. Record it with -c3-record; played on its own, it films nothing.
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

-- Eases from 0 at frame from to 1 at frame to.
local function ramp(frame: number, from: number, to: number): number
   return ease((frame - from) / (to - from))
end

-- A focal length that shows field degrees from the top of the view to
-- its bottom, at whatever size the view is drawn.
local function focal(field: number): number
   return client.camera.get().rows * 25.4 / (768 * math.tan(math.rad(field / 2)))
end

-- Aims the camera at a point a little above the ground, distance back
-- from it: at the end of the shot it looks along the soldiers' chests.
local function aim(
   x: number,
   z: number,
   distance: number,
   pitch: number,
   heading: number,
   field: number
)
   local yaw, down = math.rad(heading), math.rad(pitch)
   local back = distance * math.cos(down)
   client.camera.set {
      x = x - back * math.sin(yaw),
      z = z - back * math.cos(yaw),
      height = client.terrain.surface(v(x, 0, z)) + 0.43 + distance * math.sin(down),
      heading = heading,
      pitch = pitch,
      focal = focal(field),
   }
end

-- Whether the shot plays from the replay; the map editor keeps its own
-- world and has none, so there it plays on from the live match.
local replaying = false

-- The sky over the shot's frames: the sun sinks from mid-afternoon to
-- dusk, faster in the second half, under a light, steady cloud. Over the
-- replay only what is drawn changes; live, the match's sky does.
local function dusk(frame: number)
   local hour = 15.4 + 4.0 * ramp(frame, 48, 283) + 2.85 * ramp(frame, 270, 592)
   if replaying then
      client.replay.sky { hour = hour, clouds = 38, precipitation = 0, wind = v(0.70, 0, 0.25) }
   else
      server.editing.environment(hour, 0.70, 0.25, 38, 0)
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
   rules = { resources = "millions", cheats = "on", ["start-paused"] = "on" },
   countries = {
      { nation = "eng", team = 1, color = 0, name = "West" },
      { nation = "tur", team = 2, color = 1, name = "East" },
   },
}
server.time.pause()
stage.countries { "eng", "tur" }
client.screen.interface(false)
client.screen.fog(false)
client.screen.markers(false)
server.time.speed(1)
stage.clear_armies()
server.diplomacy.set(1, 2, true)
server.diplomacy.set(2, 1, true)
dusk(0)
local X, Z = 0, -94
for i, id in server.editing.near(v(X, 0, Z), 35) do
   if server.exists(id) then
      server.editing.remove(id)
   end
   if i % 16 == 0 then
      frames(1)
   end
end
stage.building("eurmil", X - 23, Z - 4)
stage.building("enghou", X - 18, Z - 13)
stage.building("enghou", X + 17, Z - 14)
stage.building("engcen", X + 23, Z - 24)
stage.building("enghou", X - 9, Z - 23)
stage.building("enghou", X - 1, Z - 26)
stage.building("enghou", X + 6, Z - 26)
stage.building("eurmil", X + 15, Z - 22)
stage.building("turcen", X + 25, Z + 25, { slot = 2 })
-- Two rows of pines frame the clearing, with gaps.
for side = -1, 1, 2 do
   for j = 0, 33 do
      local x = X + (12 + j % 4 * 1.72 + math.sin(j * 3.13)) * side
      local z = Z - 20 + j * 1.15
      if j % 6 == 0 then
         frames(1)
      end
      if j % 5 ~= 0 then
         pcall(stage.scenery, "pine1", x, z)
      end
   end
   frames(1)
end

local men = {}
for sign = -1, 1, 2 do
   local flank =
      stage.units("musketeer", 48, X + sign * 5.55, Z - 7.1, { columns = 8, spacing = 0.76 })
   table.move(flank, 1, #flank, #men + 1, men)
end
local center = stage.units("musketeer", 8, X, Z - 7.4, { columns = 2, spacing = 0.73 })
table.move(center, 1, #center, #men + 1, men)
local ranks = stage.units("pikeman", 124, X, Z - 13.8, { columns = 31, spacing = 0.7 })
local far = stage.units(
   "jannisary",
   128,
   X,
   Z + 5.25,
   { slot = 2, columns = 32, spacing = 0.76, facing = 180 }
)
local line = stage.units("cannon", 2, X, Z - 6.4, { columns = 2, spacing = 3.0 })
-- Every gun holds until its volley's moment.
for _, group in { men, ranks, far, line } do
   stage.hold_fire(group)
end
-- The janissaries outlast the volleys, so their line stays standing.
for _, id in far do
   server.editing.health(id, 5000, 5000)
end
cinema.start()
server.time.speed(1)
server.time.resume()
cinema.wait_until(function()
   return client.unit(line[1]) ~= nil
end, 30, "the guns are placed")

-- The volleys, each at its moment of the match: the musketeers first,
-- each at the janissary across from it, then the guns, then the reply.
local function beat(at: number)
   cinema.wait_until(function()
      return server.match.seconds() >= at
   end, 80, "the volley's moment")
end
beat(10.0625)
stage.open_fire(men)
for _, id in men do
   local across = math.clamp(16 - math.floor(assert(server.unit(id)).position.x / 0.76), 1, 32)
   local why = orders.attack({ id }, far[across])
   assert(not why, tostring(why))
end
beat(11.2)
stage.open_fire(line)
for i, id in line do
   local why = orders.attack({ id }, far[if i == 1 then 18 else 15])
   assert(not why, tostring(why))
end
beat(12.7)
stage.open_fire(far)
beat(24)
server.time.pause()

replaying = scenario.replay()
if replaying then
   client.replay.pause(true)
   client.replay.watch(0)
   client.replay.fog(false)
   client.replay.seek(1.3125)
   client.replay.speed(1)
end
client.screen.interface(false)
client.screen.markers(false)

-- The playback's speed: the match's own live, the replay's from its file.
local function speed(rate: number)
   if replaying then
      client.replay.speed(rate)
   else
      server.time.speed(rate)
   end
end

-- The camera sinks and closes in over most of the shot, then drifts
-- aside while the volley plays slowed down.
local function move(i: number)
   local f = ease(i / 690)
   local drift = ease((i - 560) / 464)
   aim(
      X - 4.1 + 0.42 * f + 1.05 * drift,
      Z - 7.1 - 0.1 * f - 0.24 * drift,
      23.5 - 10.95 * f,
      17 - 8.5 * f,
      144 + 7 * f,
      20.5 - 6.1 * f
   )
end

cinema.start()
-- Lighter gun smoke than the battles', so the low sun shows through it.
client.screen.smoke(1.5, 1.3)
move(0)
dusk(0)
frames(8)
local count = scenario.shot { name = "afterglow", seconds = 16.6 }
-- The rail counts sixty steps a second whatever the video's rate, so the
-- shot frames alike at any rate.
local scale = 996 / count
local slowed, resumed = false, false
if replaying then
   client.replay.pause(false)
else
   server.time.resume()
end
-- One frame drawn a step; the sky runs a little ahead of the camera so
-- the sun is down by the end. The shot runs a little long, so its last
-- frame is drawn before the cut.
for i = 0, count + 27 do
   local step = i * scale
   if not slowed and step >= 576 then
      slowed = true
      speed(0.40)
   elseif not resumed and step >= 768 then
      resumed = true
      speed(1)
   end
   move(step)
   dusk(math.min(1024, math.floor(step * 1.14)))
   client.time.frame()
end
if replaying then
   client.replay.pause(true)
else
   server.time.pause()
end
scenario.cut()
return "done"
