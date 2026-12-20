--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The free camera angle: over an English town, while peasants go about
-- their work, the view tilts down toward the horizon and swings around, the
-- pointer drifting as a hand on the mouse would. A player turns it with Alt
-- and the middle mouse button; the shot moves the camera itself, so it
-- frames alike on every machine. Record it with -c3-record; played on its own, it films nothing.
local cinema = require "@lib/cinema"
local client = require "@engine/client"
local orders = require "@lib/orders"
local scenario = require "@engine/scenario"
local server = require "@engine/server"
local stage = require "@lib/stage"

local function frames(count: number)
   for _ = 1, count do
      client.time.frame()
   end
end

local function v(x: number, z: number): vector
   return vector.create(x, 0, z)
end

local function ease(t: number): number
   t = math.clamp(t, 0, 1)
   return t * t * (3 - 2 * t)
end

-- A focal length that shows field degrees from the top of the view to
-- its bottom, at whatever size the view is drawn.
local function focal(field: number): number
   return client.camera.get().rows * 25.4 / (768 * math.tan(math.rad(field / 2)))
end

local function camera(
   x: number,
   z: number,
   distance: number,
   pitch: number,
   yaw: number,
   field: number
)
   local heading, down = math.rad(yaw), math.rad(pitch)
   local eye = distance * math.cos(down)
   client.camera.set {
      x = x - eye * math.sin(heading),
      z = z - eye * math.cos(heading),
      height = client.terrain.surface(v(x, z)) + distance * math.sin(down),
      heading = yaw,
      pitch = pitch,
      focal = focal(field),
   }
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
client.screen.markers(true)
server.time.speed(1)
server.diplomacy.set(1, 2, false)
server.diplomacy.set(2, 1, false)
server.editing.environment(16.7, 0.45, 0.25, 16, 0)
stage.clear_armies()

for _, point in
   {
      { -106, -34, 20 },
      { -79, -32, 18 },
      { -86, -55, 20 },
      { -106, -61, 14 },
      { -64, -43, 13 },
      { -72, -14, 9 },
      { -115, -75, 18 },
   }
do
   stage.clear(point[1], point[2], point[3])
end

local function building(name: string, x: number, z: number): number
   local id = stage.building(name, x, z)
   frames(1)
   return id
end

stage.building("auscen", 30, -6, { slot = 2 })
stage.unit("peaaus", 33, -10, { slot = 2, country = "aus" })
building("engcen", -99, -36)
local mill = building("eurmil", -89, -51)
building("engbar", -82, -34)
building("engbar", -72, -42)
building("engbar", -94, -43)
building("engbla", -104, -54)
building("engaca", -112, -34)
building("enghou", -99, -61)
building("enghou", -90, -28)
building("enghou", -76, -55)
building("eurtow", -62, -35)
stage.scenery("minegold", -72, -25)
building("eurgol", -72, -25)

-- A fixed seed, so every recording plants the same trees.
local randomState = 2479
local function random(): number
   randomState = (randomState * 16807) % 2147483647
   return randomState / 2147483647
end

local function pines(cx: number, cz: number, radius: number, count: number)
   for index = 1, count do
      local angle = random() * math.pi * 2
      local distance = math.sqrt(random()) * radius
      local x, z = cx + math.cos(angle) * distance, cz + math.sin(angle) * distance
      -- A tree that does not fit among the buildings is left out.
      if not server.terrain.water(v(x, z)) then
         pcall(stage.scenery, "pine1", x, z)
      end
      if index % 6 == 0 then
         frames(1)
      end
   end
end

pines(-116, -44, 17, 38)
pines(-62, -57, 14, 28)
pines(-118, -72, 18, 44)
pines(-87, -16, 6.6, 28)
pines(-79, -18, 3.8, 18)
pines(-64, -30, 3.8, 11)
pines(-94, -26, 4.2, 15)
pcall(stage.scenery, "cart1", -75, -23)
pcall(stage.scenery, "barrel1", -73, -28)
local shrubs = { "oak1", "leaftree2", "burch1", "pine2", "bushes2" }
for _, group in
   {
      { -78, -19, 5, 14 },
      { -92, -28, 3, 7 },
      { -96, -44, 3, 4 },
      { -103, -45, 5, 9 },
      { -71, -51, 4, 8 },
      { -65, -34, 3, 11 },
   }
do
   for i = 1, group[4] do
      local x, z = group[1] + (random() - 0.5) * group[3], group[2] + (random() - 0.5) * group[3]
      pcall(stage.scenery, shrubs[(i - 1) % 5 + 1], x, z)
      frames(1)
   end
end
for _, prop in
   {
      { name = "hay", x = -81, z = -25 },
      { name = "cart2", x = -75, z = -29 },
      { name = "barrel4", x = -88, z = -38 },
      { name = "barrel2", x = -86, z = -38 },
      { name = "cart4", x = -79, z = -40 },
      { name = "hay", x = -91, z = -46 },
      { name = "flowers2", x = -77, z = -22 },
      { name = "flowers1", x = -76, z = -23 },
      { name = "bushes1", x = -69, z = -26 },
      { name = "bushes3", x = -70, z = -25 },
   }
do
   pcall(stage.scenery, prop.name, prop.x, prop.z)
   frames(1)
end
pines(-62, -40, 4, 9)
pines(-96, -57, 5, 16)
pines(-108, -28, 3, 7)
pines(-69, -50, 3, 6)
pines(-76, -35, 1.8, 3)
for _, h in
   {
      { -109, -41 },
      { -96, -20 },
      { -87, -20 },
      { -102, -27 },
      { -77, -47 },
      { -68, -34 },
      { -67, -29 },
      { -93, -53 },
      { -101, -50 },
   }
do
   pcall(stage.building, "enghou", h[1], h[2])
   frames(1)
end

local miners = {}
for _, p in { { -76, -29 }, { -79, -29 }, { -82, -28 }, { -85, -28 }, { -88, -26 } } do
   table.insert(miners, stage.unit("peaeng", p[1], p[2], { facing = 70 }))
end
local farmers = stage.units("peaeng", 12, -89, -63, { columns = 6, spacing = 1.1 })
local carriers = stage.units("peaeng", 8, -103, -25, { columns = 4, spacing = 1.1 })
stage.verify(miners, 5, 1)

local function select(ids: { number })
   local selected = client.sets.query { ids = ids }
   client.selection.set(selected)
end

cinema.start()
cinema.interface(true)
client.screen.markers(true)
client.screen.part("build", false)
server.time.speed(2)
server.time.resume()
cinema.wait_until(function()
   return server.match.seconds() >= 1
end, 60, "the town wakes")
orders.gather(farmers, mill)
orders.move(carriers, v(-84, -44))
select(farmers)
camera(-92, -40, 112, 47, 12, 24)
local hand = cinema.screen(0.48, 0.49)
cinema.glide(hand, 0)
orders.move(miners, v(-73, -26))
frames(25)
local seconds = 6.6
local count = scenario.shot { name = "angle", seconds = seconds, panels = true }
-- The turn is timed in frames at 60 a second; scale turns those into the
-- frames drawn at the video's rate.
local scale = seconds * 60 / count

-- The turn: the view tilts over the first stretch, swings around from a
-- little later, and lifts back a touch at its end, each eased, as a
-- hand's drag starts, carries on and settles.
local function between(from: number, to: number, i: number): number
   return ease((i - from) / (to - from))
end
frames(math.round(52 / scale))
for step = 1, math.round(247 / scale) do
   local i = step * scale
   local tilt = between(0, 169, i)
   local turn = between(40, 225, i)
   local rise = between(187, 247, i)
   camera(-92, -40, 112, 47 - 20 * tilt + 4.4 * rise, 12 + 20 * turn, 24)
   cinema.glide(cinema.screen(hand.x + 0.0128 * turn, hand.z - 0.025 * tilt + 0.0056 * rise), 0)
   frames(1)
end
frames(math.round(129 / scale))
scenario.cut()
return "done"
