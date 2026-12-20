--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Control groups and the fog of war, on an English island town. In the
-- first shot the player's hand is on the HUD: a click on control group 1
-- and its hotkey take the hussars, and a right click sends them south
-- toward an Austrian watchtower. The two shots after it replay that ride
-- through the player's own fog of war, first without and then with the
-- fog's clouds, so the two read side by side. Record it with -c3-record; played on its own, it films nothing.
local cinema = require "@lib/cinema"
local client = require "@engine/client"
local orders = require "@lib/orders"
local scenario = require "@engine/scenario"
local server = require "@engine/server"
local stage = require "@lib/stage"

-- The film's shots: how long each runs and what it shows.
local shots: { [string]: scenario.C3ScriptShot } = {
   groups = { name = "groups", seconds = 7, panels = true, effects = { fog_clouds = false } },
   plain = { name = "plain", seconds = 9.22, panels = true, effects = { fog_clouds = false } },
   clouds = { name = "clouds", seconds = 9.22, panels = true, effects = { fog_clouds = true } },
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

for _, p in
   {
      { -106, -34, 19 },
      { -79, -32, 17 },
      { -86, -55, 19 },
      { -106, -61, 13 },
      { -64, -43, 12 },
      { -72, -14, 8 },
      { -115, -75, 18 },
   }
do
   clear(p[1], p[2], p[3])
end
server.editing.environment(16.85, 1.3, 0.8, 14, 0)
local hall = house("engcen", -99, -36)
local mill = house("eurmil", -89, -51)
local bar = house("engbar", -82, -34)
house("engbla", -104, -54)
house("engaca", -112, -34)
house("eurmil", -108, -73)
house("eurtow", -62, -35)
house("auscen", 31, -7, 2)
stage.unit("peaaus", 30, -2, { slot = 2 })
stage.scenery("minegold", -72, -25)
local mine = house("eurgol", -72, -25)
stage.along("eurpor", -50, -25, -14, -25, { facing = 90 })
for _, p in
   {
      { -99, -24 },
      { -93, -26 },
      { -103, -19 },
      { -89, -18 },
      { -112, -22 },
      { -121, -26 },
      { -108, -28 },
      { -99, -62 },
      { -115, -52 },
      { -79, -47 },
      { -74, -48 },
      { -67, -42 },
      { -73, -36 },
      { -87, -64 },
      { -84, -74 },
      { -96, -79 },
      { -88, -86 },
      { -70, -59 },
      { -111, -46 },
      { -58, -28 },
   }
do
   house("enghou", p[1], p[2])
end
for _, g in
   {
      { -117, -43, 7, 22 },
      { -95, -59, 4, 9 },
      { -77, -69, 5, 12 },
      { -76, -43, 4, 7 },
      { -94, -43, 3, 7 },
      { -109, -63, 4, 15 },
      { -82, -20, 4, 7 },
      { -59, -44, 8, 25 },
      { -104, -83, 9, 38 },
      { -70, -79, 7, 18 },
      { -130, -62, 9, 33 },
      { -96, -79, 4, 8 },
      { -95, -90, 3, 7 },
      { -69, -88, 4, 8 },
      { -104, -109, 6, 16 },
      { -81, -103, 5, 12 },
      { -61, -74, 5, 11 },
   }
do
   grove(g[1], g[2], g[3], g[4])
end
local men = stage.units("peaeng", 10, -84, -28, { columns = 5, spacing = 1.1 })
local farm = stage.units("peaeng", 28, -88, -53, { columns = 7, spacing = 0.93 })
local work = stage.units("peaeng", 13, -102, -38, { columns = 5 })
local scouts = stage.units(
   "hussarhun",
   19,
   -80,
   -70,
   { country = "aus", columns = 6, spacing = 1.6, facing = 184 }
)
house("eurtow", -115, -112, 2)
stage.units("musketeeraus", 32, -110, -107, { slot = 2, columns = 7, spacing = 1.1 })
cinema.start()

aim(-88, -37, 60, 28, 33, 23)
server.time.resume()
ready(2)
orders.gather(men, mine)
orders.gather(farm, mill)
orders.move(work, v(-69, 0, -36))
orders.produce(hall, "eng/peaeng", 7)
orders.produce(bar, "eng/pikeman", 5)
server.time.speed(4)
ready(15)
server.time.speed(1)
server.time.pause()
frames(10)

cinema.interface(true)
client.screen.part("build", false)
aim(-83, -32, 58, 39, 12, 25, 0)

local function select(ids: { number })
   local set = client.sets.query { ids = ids }
   client.selection.set(set)
end

select { bar }
frames(20)
-- The workers and the hussars go into control groups 2 and 1 with the
-- player's hotkeys, and the panel of groups opens, so the shot can
-- pick group 1 from it.
select(work)
cinema.press("Digit2", { "LeftCtrl" })
select(scouts)
cinema.press("Digit1", { "LeftCtrl" })
select { bar }
client.screen.fog(true)
if not client.ui.shown "hud-control-group-1" then
   assert(not client.ui.press "hud-control-groups-toggle", "the control groups open")
end
aim(-96, -94, 77, 34, 181, 29, 0)
select(scouts)
orders.move(scouts, v(-83, 0, -80))
server.time.resume()
frames(42)
server.time.pause()
select { bar }

-- The camera's rail over the ride south, by frames of the first shot at
-- 60 a second; each shot's scale turns those into the frames drawn at the
-- video's rate.
local function rail(i: number)
   local f = ease((i - 220) / 213)
   local sail = ease((i - 433) / 510)
   aim(-80 + f + 3.1 * sail, -94 - 10 * f - 8.1 * sail, 73 + 9 * f, 35 + 4 * f, 174, 26 + 3 * f, 0)
end
rail(0)

-- A right click on the ground once before the shot, so the move
-- preview's art is loaded before the click the shot shows.
select(scouts)
if client.camera.screen(v(-83, 0, -80), 0) then
   cinema.click(v(-83, 0, -80), { right = true, seconds = 0 })
end
server.time.resume()
frames(64)
server.time.pause()
select { bar }
frames(24)

local onset = server.match.seconds()
rail(0)
local scale = 7 * 60 / scenario.shot(shots.groups)
server.time.resume()
rail(0)
local group = client.ui.where "hud-control-group-1"
cinema.glide(if group then cinema.screen(group.x, group.z) else cinema.screen(0.052, 0.234), 0.72)
frames(math.round(48 / scale))
cinema.press "Digit1"
frames(math.round(68 / scale))
cinema.glide(scouts[1], 0.43)
local target = v(-73, 0, -110)
cinema.click(target, { right = true, seconds = 0.64 })
orders.move(scouts, target)
-- The rail follows the match's clock, whatever the clicks took.
local elapsed = math.floor((server.match.seconds() - onset) * 60 + 0.5)
for step = 0, math.round((1000 - elapsed) / scale) do
   rail(elapsed + step * scale)
   frames(1)
end
server.time.pause()
scenario.cut()

-- The same ride, replayed in the player's view, whose fog hides the
-- Austrian ground ahead. The map editor keeps its own world and has no
-- replay, so there the ride plays on live under the player's fog.
local replaying = scenario.replay()
local replay = client.replay
if replaying then
   replay.pause(true)
   replay.watch(1)
   replay.fog(true)
else
   client.screen.fog(true)
end
client.screen.interface(false)
client.screen.markers(false)
for _, name in { "plain", "clouds" } do
   if replaying then
      replay.seek(onset + 6.3125)
      replay.speed(1)
      replay.fog(true)
   end
   cinema.start()
   rail(379)
   frames(9)
   local count = scenario.shot(shots[name])
   local step = (shots[name].seconds :: number) * 60 / count
   if replaying then
      replay.pause(false)
   else
      server.time.resume()
   end
   for i = 0, count + 16 do
      rail(379 + i * step)
      frames(1)
   end
   if replaying then
      replay.pause(true)
   else
      server.time.pause()
   end
   scenario.cut()
end
return "done"
