--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Two fleets trade broadsides among the islands as a squall comes in: the
-- clouds close over a clear afternoon, the light goes and the rain starts
-- while the guns fire, with a short slowdown on a volley. The battle plays
-- live first, then the shot films its replay under a sky the script brings
-- the squall into. Record it with -c3-record; played on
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
   weather_seed = 155,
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
-- At peace while the fleets take their places, so no gun fires early.
server.diplomacy.set(1, 2, false)
server.diplomacy.set(2, 1, false)

-- Whether the shot plays from the replay; the map editor keeps its own
-- world and has none, so there it plays on from the live match.
local replaying = false

-- The sky over the squall's frames: the hour goes from afternoon toward
-- dusk, the clouds close in and the rain follows them. Over the replay
-- only what is drawn changes; live, the match's sky does.
local function squall(frame: number)
   local hour = 16.5 + 4.4 * ramp(frame, 73, 408)
   local clouds = math.round(5 + 93 * ramp(frame, 48, 241))
   local rain = math.round(10 * ramp(frame, 200, 409))
   if replaying then
      client.replay.sky {
         hour = hour,
         clouds = clouds,
         precipitation = rain,
         wind = v(0.30, 0, -0.13),
      }
   else
      server.editing.environment(hour, 0.30, -0.13, clouds, rain)
   end
end
squall(0)

-- A town on each side keeps both countries in the match.
house("engcen", -91, -50)
house("auscen", 30, -6, 2)
stage.unit("peaeng", -86, -58)
stage.unit("peaaus", 35, -11, { slot = 2 })
-- The ships take far more than their own hit points, so none sinks
-- before the shot ends.
local navy, opposing = {}, {}
for i, p in
   {
      { -22, -72 },
      { -24, -59 },
      { -16, -85 },
      { -14, -95 },
      { -26, -91 },
      { -6, -65 },
      { -15, -50 },
   }
do
   local kind = if i % 3 == 1 then "linearship18" elseif i == 6 then "ketch18" else "frigate18"
   local id = stage.unit(kind, p[1], p[2], { facing = 25 })
   server.editing.health(id, 50000, 50000)
   table.insert(navy, id)
end
for i, p in { { 6, -55 }, { 19, -72 }, { 31, -57 }, { 7, -83 }, { 21, -45 }, { 35, -78 } } do
   local kind = if i % 2 == 1 then "frigate18" else "linearship18"
   local id = stage.unit(kind, p[1], p[2], { slot = 2, facing = 207 })
   server.editing.health(id, 50000, 50000)
   table.insert(opposing, id)
end
stage.hold_fire(navy)
stage.hold_fire(opposing)
cinema.start()
aim(-6, -71, 86, 25, 130, 27, 1.8)
server.time.resume()
server.time.speed(5)
ready(15.5)
orders.move({ navy[1] }, v(-2, 0, -56))
orders.move({ navy[3] }, v(-8, 0, -70))
orders.move({ navy[5] }, v(-16, 0, -78))
ready(23.5)
server.time.pause()
server.diplomacy.set(1, 2, true)
server.diplomacy.set(2, 1, true)
stage.open_fire(navy)
stage.open_fire(opposing)
for i, id in navy do
   orders.attack({ id }, opposing[(i - 1) % #opposing + 1])
end
for i, id in opposing do
   server.submit(2, { attack = { unit_ids = { id }, target_id = navy[(i - 1) % #navy + 1] } })
end
server.time.resume()
server.time.speed(1.4)
ready(40)
server.time.pause()

replaying = scenario.replay()
if replaying then
   client.replay.pause(true)
   client.replay.watch(0)
   client.replay.fog(false)
   client.replay.seek(26.9375)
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

-- A slow push in toward the line of fire, at a fixed height over the sea.
local function glide(t: number)
   local s = ease(t)
   aim(-6 + 5.2 * s, -67 + 4.8 * s, 75 - 5 * s, 26, 125, 26, 2.7)
end

local seconds = 9.17
cinema.start()
-- The volleys hang in heavy smoke that lingers and spreads wide.
client.screen.smoke(2.1, 1.55)
glide(0)
squall(0)
frames(6)
local count = scenario.shot { name = "squall", seconds = seconds }
-- The rail counts sixtieths of a second, so the shot covers the same
-- stretch at any recording rate.
local scale = seconds * 60 / count
if replaying then
   client.replay.pause(false)
else
   server.time.speed(1)
   server.time.resume()
end
-- One frame drawn a step; the shot runs a little long, so its last
-- frame is drawn before the cut.
local slowed, resumed = false, false
for i = 0, count + 5 do
   local f = i * scale
   if not slowed and f >= 426 then
      slowed = true
      speed(0.5)
   elseif not resumed and f >= 476 then
      resumed = true
      speed(1)
   end
   glide(math.clamp(i / count, 0, 1))
   squall(f)
   client.time.frame()
end
if replaying then
   client.replay.pause(true)
else
   server.time.pause()
end
scenario.cut()
return "done"
