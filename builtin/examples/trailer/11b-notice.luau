--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Clickable events: over an English town at work, an academy finishes its
-- study and the notice of it shows at the left of the HUD; the pointer goes
-- to the line and clicks it, which takes the camera to the academy, selects
-- it and outlines the study it finished. Record it with -c3-record; played on its own, it films nothing.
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

-- A focal length that shows field degrees from the top of the view to
-- its bottom, at whatever size the view is drawn.
local function focal(field: number): number
   return client.camera.get().rows * 25.4 / (768 * math.tan(math.rad(field / 2)))
end

-- Aims the camera at a point on the ground distance back from it.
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
      height = client.terrain.surface(v(x, z)) + distance * math.sin(down),
      heading = heading,
      pitch = pitch,
      focal = focal(field),
   }
end

scenario.play {
   -- The HUD shows, so its language is the film's, not the player's.
   settings = { Locale = "en", InterfaceScale = "3" },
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

-- A town on each side keeps both countries in the match.
stage.building("auscen", 30, -6, { slot = 2 })
stage.unit("peaaus", 33, -10, { slot = 2, country = "aus" })
building("engcen", -99, -36)
local mill = building("eurmil", -89, -51)
building("engbar", -82, -34)
building("engbar", -72, -42)
building("engbar", -94, -43)
building("engbla", -104, -54)
local academy = building("engaca", -112, -34)
building("enghou", -99, -61)
building("enghou", -90, -28)
building("enghou", -76, -55)
building("eurtow", -62, -35)
stage.scenery("minegold", -72, -25)
local mine = building("eurgol", -72, -25)
building("engart", -120, -52)
local squad = stage.units("peaeng", 6, -104, -40, { columns = 3, spacing = 1.1 })

-- The same woods on every run: a fixed seed for the trees' places.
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
      pcall(
         stage.scenery,
         ({ "oak1", "leaftree2", "burch1", "pine2", "bushes2" })[(i - 1) % 5 + 1],
         x,
         z
      )
      frames(1)
   end
end
local props: { { any } } = {
   { "hay", -81, -25 },
   { "cart2", -75, -29 },
   { "barrel4", -88, -38 },
   { "barrel2", -86, -38 },
   { "cart4", -79, -40 },
   { "hay", -91, -46 },
   { "flowers2", -77, -22 },
   { "flowers1", -76, -23 },
   { "bushes1", -69, -26 },
   { "bushes3", -70, -25 },
}
for _, prop in props do
   pcall(stage.scenery, prop[1], prop[2], prop[3])
   frames(1)
end
pines(-62, -40, 4, 9)
pines(-96, -57, 5, 16)
pines(-108, -28, 3, 7)
pines(-69, -50, 3, 6)
pines(-76, -35, 1.8, 3)
pines(-118, -28, 3.8, 11)
pines(-112, -20, 5, 21)
pines(-125, -33, 4, 12)
pines(-119, -45, 5, 12)
for _, h in
   {
      { -117, -39 },
      { -116, -22 },
      { -119, -34 },
      { -109, -24 },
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

-- The town's roads: each the radius of the brush that paints it and the
-- points it runs through.
local roads: { { radius: number, points: { vector } } } = {
   { radius = 1.25, points = { v(-94, -29), v(-86, -30), v(-74, -31), v(-62, -28), v(-51, -25) } },
   { radius = 1.15, points = { v(-86, -30), v(-87, -42), v(-81, -46), v(-71, -44), v(-63, -35) } },
}
for _, road in roads do
   server.terrain.road { tile = "ground1", radius = road.radius, points = road.points }
end

local miners = {}
for _, p in { { -76, -29 }, { -79, -29 }, { -82, -28 }, { -85, -28 }, { -88, -26 } } do
   table.insert(miners, stage.unit("peaeng", p[1], p[2], { facing = 70 }))
end
local farmers = stage.units("peaeng", 12, -89, -63, { columns = 6, spacing = 1.1 })
local carriers = stage.units("peaeng", 8, -103, -25, { columns = 4, spacing = 1.1 })
stage.verify(miners, 5, 1)

-- The academy's study, which the shot waits for, and the ticks it has left.
local study = "eng/engaca.21"
local function remaining(): number
   local state = server.components.ResearchHostState(academy)
   return if state and state.research.value ~= 0 then state.finish_tick - server.match.tick() else 0
end

local function select(ids: { number })
   local chosen = client.sets.query { ids = ids }
   client.selection.set(chosen)
end

cinema.start()
cinema.interface(true)
cinema.cursor(true)
client.screen.markers(true)
client.screen.part("build", false)
server.time.resume()
server.time.speed(4)
cinema.wait_until(function()
   return server.match.seconds() >= 1
end, 60, "the town wakes")
orders.gather(farmers, mill)
orders.gather(miners, mine)
orders.move(carriers, v(-81, -44))
local why = server.submit(1, { research = { host_id = academy, research = study } })
assert(not why, tostring(why))
cinema.wait_until(function()
   return remaining() > 0
end, 15, "the academy studies")
server.time.speed(8)
cinema.wait_until(function()
   return remaining() <= 82
end, 65, "the study nearly done")
server.time.pause()
select(farmers)
aim(-87, -48, 48, 31, 16, 24)
frames(10)
server.time.speed(1)

local seconds = 9.83
scenario.shot { name = "events", seconds = seconds, panels = true }
-- Frame time, which a recording steps by its own rate, so the waits
-- below last alike at any rate.
local opened = client.time.now()
local function hold(steps: number)
   local until_ = client.time.now() + steps / 60
   while client.time.now() < until_ do
      client.time.frame()
   end
end
server.time.resume()
cinema.glide(cinema.screen(0.55, 0.38), 0.53)
orders.move(squad, v(-113, -38))
cinema.wait_until(function()
   return remaining() == 0
end, 16, "the study is done")

-- The newest notice of a finished study, which a click takes somewhere.
local function finished(): client.C3ScriptHudNotice?
   local found = nil
   for _, notice in client.hud.notices() do
      if notice.message == client.enums.LogMessage.UpgradeDone and notice.place then
         found = notice
      end
   end
   return found
end
cinema.wait_until(function()
   return finished() ~= nil
end, 4, "the notice of the finished study")
local notice = assert(finished())
local line = assert(client.ui.where(notice.selector))
cinema.glide(cinema.screen(line.x, line.z), 1.18)
hold(66)
-- The click's camera jump is the game's: the script lets the camera go first.
client.camera.release()
local refused = client.ui.press(notice.selector)
assert(not refused, tostring(refused))
hold(4)
local done = client.ui.find("research:" .. study)
if done then
   local at = assert(client.ui.where(done))
   cinema.glide(cinema.screen(at.x, at.z), 0.5)
end
-- The shot runs a little long, so its last frame is drawn before the cut.
while client.time.now() - opened < seconds + 5 / 60 do
   client.time.frame()
end
server.time.pause()
scenario.cut()
return "done"
