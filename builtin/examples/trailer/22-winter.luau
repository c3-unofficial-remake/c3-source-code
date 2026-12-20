--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- A winter battle in a snowy pine basin: Scottish highlanders, grenadiers,
-- cuirassiers, dragoons and guns against an Austrian army of the same make,
-- some two thousand men. Three shots follow it live: close on a Scottish
-- line as the fronts meet, the Austrian cavalry wing's counter-charge as
-- the light goes, and a slow pull-back over the whole field at dusk. It
-- shows a large battle in falling snow, with the smoke and the light of
-- every volley. Record it with -c3-record; played on its
-- own, it films nothing.
local cinema = require "@lib/cinema"
local client = require "@engine/client"
local scenario = require "@engine/scenario"
local server = require "@engine/server"
local stage = require "@lib/stage"

-- The film's shots: how long each runs and what it shows.
local shots: { [string]: scenario.C3ScriptShot } = {
   close = { name = "close", seconds = 6.1 },
   counter = { name = "counter", seconds = 6 },
   reveal = { name = "reveal", seconds = 13 },
}

local function frames(count: number)
   for _ = 1, count do
      client.time.frame()
   end
end

local function v(x: number, z: number): vector
   return vector.create(x, 0, z)
end

local function smooth(t: number): number
   t = math.clamp(t, 0, 1)
   return t * t * (3 - 2 * t)
end

-- A focal length that shows field degrees from the top of the view to
-- its bottom, at whatever size the view is drawn.
local function focal(field: number): number
   return client.camera.get().rows * 25.4 / (768 * math.tan(math.rad(field / 2)))
end

scenario.play {
   map = {
      generator = "classic",
      size = "normal",
      shape = "land",
      season = "winter",
      relief = "perfect-plain",
      mines = "rich",
      seed = "8142",
   },
   weather_seed = 3021,
   rules = { resources = "millions", cheats = "on", ["start-paused"] = "on" },
   countries = {
      { nation = "sco", team = 1, color = 0, name = "North Watch" },
      { nation = "aus", team = 2, color = 1, name = "River Guard" },
   },
}

server.time.pause()
stage.countries { "sco", "aus" }
client.screen.interface(false)
client.screen.fog(false)
client.screen.markers(false)
server.time.speed(1)
server.editing.environment(16.55, 0.34, 0.1, 21, 6)
stage.clear_armies()
-- At peace until the armies stand ready, so no one fires early.
server.diplomacy.set(1, 2, false)
server.diplomacy.set(2, 1, false)

-- Leave the surrounding generated map intact, while making a clear basin for
-- the staged action and two visible approaches through the snow.
for x = -70, 70, 12 do
   for z = -70, 70, 12 do
      for i, id in server.editing.near(v(x, z), 9.2) do
         if server.exists(id) then
            server.editing.remove(id)
         end
         if i % 10 == 0 then
            frames(1)
         end
      end
      frames(1)
   end
end

-- A building that does not fit the ground is left out.
local function building(name: string, x: number, z: number, slot: number)
   local ok = pcall(stage.building, name, x, z, { slot = slot })
   if ok then
      frames(1)
   end
end

building("scocen", -91, -49, 1)
building("auscen", 88, 52, 2)
building("scohou", -73, -55, 1)
building("aushou", 69, 58, 2)

-- A fixed seed, so every recording plants the same trees.
local randomState = 9173
local function random(): number
   randomState = (randomState * 48271) % 2147483647
   return randomState / 2147483647
end

local conifers = { "pine1", "fir2", "spruce1", "pine3", "pine2" }

local function pines(cx: number, cz: number, radius: number, count: number)
   for index = 1, count do
      local angle = random() * math.pi * 2
      local distance = math.sqrt(random()) * radius
      local x, z = cx + math.cos(angle) * distance, cz + math.sin(angle) * distance
      if not server.terrain.water(v(x, z)) then
         pcall(stage.scenery, conifers[1 + index % 5], x, z)
      end
      if index % 8 == 0 then
         frames(1)
      end
   end
end

pines(-92, 63, 23, 62)
pines(-55, 67, 17, 38)
pines(82, -61, 25, 68)
pines(45, -58, 16, 34)
pines(-4, 47, 10, 26)
for _, h in
   { { -43, 22 }, { -50, 28 }, { -49, 19 }, { -41, 34 }, { -49, 13 }, { -53, 6 }, { -59, 17 } }
do
   building("scohou", h[1], h[2], 1)
end
for _, h in { { 45, -11 }, { 48, -20 }, { 54, -14 }, { 42, 16 }, { 57, -7 }, { 51, -2 }, { 49, 9 } } do
   building("aushou", h[1], h[2], 2)
end
pines(40, 22, 6, 13)
pines(-45, -20, 8, 18)

for _, g in
   {
      { -38, -39, 8, 22 },
      { -14, -48, 9, 38 },
      { 32, 44, 7, 26 },
      { -29, 41, 7, 18 },
      { -32, 15, 4, 8 },
      { -41, 7, 3, 7 },
      { 27, 32, 5, 11 },
      { 38, 8, 3, 8 },
      { 45, -27, 4, 11 },
      { 12, -39, 3, 7 },
      { -18, 34, 4, 8 },
      { 9, 31, 3, 8 },
      { -8, 43, 6, 16 },
      { 21, -32, 4, 9 },
      { 56, 23, 10, 38 },
      { 23, 57, 12, 53 },
      { -25, 58, 8, 27 },
      { 62, -18, 8, 31 },
      { -63, 25, 9, 31 },
   }
do
   pines(g[1], g[2], g[3], g[4])
end
for _, h in { { -33, 37 }, { -26, 32 }, { -35, 25 }, { -40, 41 }, { -50, 36 } } do
   building("scohou", h[1], h[2], 1)
end
for _, h in { { 10, 39 }, { 18, 43 }, { 22, 38 }, { 29, 45 }, { 12, 31 }, { 6, 45 }, { -1, 39 } } do
   building("aushou", h[1], h[2], 2)
end
building("auscen", 24, 51, 2)
building("eurmil", -4, 34, 2)

local armies: { { number } } = { {}, {} }
local foot: { { number } } = { {}, {} }
local cavalry: { { number } } = { {}, {} }
local artillery: { { number } } = { {}, {} }

local function add(side: number, group: { number }, target: { number })
   table.move(group, 1, #group, #target + 1, target)
   table.move(group, 1, #group, #armies[side] + 1, armies[side])
end

-- A nation without the preferred musician marches to a drummer.
local function musician(side: number, preferred: string): string
   return if stage.defined(preferred, side) then preferred else "drummer"
end

-- A line or a square of foot with its officer and musician, laid out
-- on a basin scaled down from the map's wider plan.
local function squad(
   side: number,
   troop: string,
   count: number,
   formation: string,
   x: number,
   z: number,
   facing: number,
   music: string
)
   local ids = {}
   local columns = if formation == "LINE" then (if count == 120 then 24 else 28) else 14
   for _, leader in { "officer", music } do
      if stage.defined(leader, side) then
         table.insert(
            ids,
            stage.unit(leader, x * 0.265, z * 0.64 + 3, { slot = side, facing = facing })
         )
      end
   end
   assert(stage.defined(troop, side), troop)
   local group = stage.units(
      troop,
      count,
      x * 0.265,
      z * 0.64,
      { slot = side, columns = columns, spacing = 0.83, facing = facing }
   )
   add(side, stage.all(ids, group), foot[side])
   frames(2)
end

squad(1, "highlander", 196, "LINE", -82, -18, 72, musician(1, "bagpiper"))
squad(1, "highlander", 196, "SQUARE", -63, -43, 48, musician(1, "bagpiper"))
squad(1, "highlander", 196, "LINE", -96, 22, 104, musician(1, "bagpiper"))
squad(1, "grenadier", 120, "LINE", -46, 7, 82, musician(1, "bagpiper"))

squad(2, "musketeeraus", 196, "LINE", 82, 19, 252, musician(2, "drummer"))
squad(2, "musketeeraus", 196, "SQUARE", 63, 45, 224, musician(2, "drummer"))
squad(2, "musketeeraus", 196, "LINE", 96, -20, 266, musician(2, "drummer"))
squad(2, "grenadier", 120, "LINE", 46, -7, 258, musician(2, "drummer"))

local function loose(
   side: number,
   country: string,
   name: string,
   count: number,
   x: number,
   z: number,
   columns: number,
   spacing: number,
   facing: number
)
   assert(stage.defined(name, side), `{country}/{name} is not in this install's roster`)
   local group = stage.units(
      name,
      count,
      x,
      z,
      { slot = side, country = country, columns = columns, spacing = spacing, facing = facing }
   )
   add(side, group, cavalry[side])
end

loose(1, "sco", "cuirassier", 120, -43, -66, 12, 2.0, 38)
loose(1, "sco", "dragoon18", 96, -14, -73, 12, 1.9, 48)
loose(1, "sco", "cuirassier", 96, -5, 59, 12, 1.9, 300)
loose(2, "aus", "cuirassier", 120, 43, 66, 12, 2.0, 218)
loose(2, "aus", "dragoon18", 96, 14, 73, 12, 1.9, 228)
loose(2, "aus", "cuirassier", 96, 5, -59, 12, 1.9, 120)

local function guns(
   side: number,
   country: string,
   name: string,
   count: number,
   x: number,
   z: number,
   facing: number
)
   assert(stage.defined(name, side), `{country}/{name} is not in this install's roster`)
   local group = stage.units(
      name,
      count,
      x,
      z,
      { slot = side, country = country, columns = count, spacing = 4.2, facing = facing }
   )
   add(side, group, artillery[side])
end

guns(1, "sco", "mortar", 12, -46, -29, 68)
guns(1, "sco", "howitzer", 6, -18, -34, 68)
guns(2, "aus", "mortar", 12, 46, 29, 248)
guns(2, "aus", "howitzer", 6, 18, 34, 248)

for side = 1, 2 do
   stage.verify(armies[side], #armies[side], side)
   stage.hold_fire(armies[side])
   frames(2)
end

-- Orders go in parts of at most 160 units, each part a little further
-- along, so the parts do not crowd onto one point.
local function submit(side: number, units: { number }, x: number, z: number, attack: boolean)
   local alive = stage.alive(units)
   for i = 1, #alive, 160 do
      local part = table.move(alive, i, math.min(i + 159, #alive), 1, {})
      local reason = server.submit(
         side,
         { move = { unit_ids = part, to = v(x, z + (i - 1) / 160 * 1.25), attack_move = attack } }
      )
      assert(not reason, tostring(reason))
   end
end

local function all(side: number): { number }
   return stage.all(foot[side], cavalry[side], artillery[side])
end

local function battle_orders()
   server.diplomacy.set(1, 2, true)
   server.diplomacy.set(2, 1, true)
   stage.open_fire(stage.all(all(1), all(2)))
   submit(1, foot[1], -4, 7, true)
   submit(2, foot[2], 4, -7, true)
end

-- Aims the camera at a point on the ground, distance back from it; a
-- close camera rises a little more, so it clears the soldiers' hats.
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
   local ground = client.terrain.surface(v(x, z))
   client.camera.set {
      x = x - eye * math.sin(heading),
      z = z - eye * math.cos(heading),
      height = ground + distance * math.sin(down) + math.max(0, 1.1 - distance / 70),
      heading = yaw,
      pitch = pitch,
      focal = focal(field),
   }
end

-- Films the live match at rate, the camera easing from one pose to the
-- other over the shot's frames at the recording's rate. It settles for a
-- few frames before the shot opens, and the shot runs a little long, so
-- its last frame is drawn before the cut.
local function window(name: string, rate: number, from: { number }, to: { number })
   server.time.speed(rate)
   camera(from[1], from[2], from[3], from[4], from[5], from[6])
   frames(10)
   local count = scenario.shot(shots[name])
   server.time.resume()
   for index = 0, count + 6 do
      local t = smooth(index / count)
      camera(
         from[1] + (to[1] - from[1]) * t,
         from[2] + (to[2] - from[2]) * t,
         from[3] + (to[3] - from[3]) * t,
         from[4] + (to[4] - from[4]) * t,
         from[5] + (to[5] - from[5]) * t,
         from[6] + (to[6] - from[6]) * t
      )
      client.time.frame()
   end
   server.time.pause()
   scenario.cut()
end

-- The roads through the scene: each the radius of the brush that
-- paints it and the points it runs through.
local roads: { { radius: number, points: { vector } } } = {
   {
      radius = 1.7,
      points = {
         v(-23, -43),
         v(-12, -29),
         v(-3, -9),
         v(6, 5),
         v(6, 20),
         v(10, 34),
         v(16, 40),
         v(25, 48),
      },
   },
   {
      radius = 1.3,
      points = { v(-50, 20), v(-28, 28), v(-15, 29), v(0, 31), v(10, 34), v(19, 36), v(37, 42) },
   },
   { radius = 1.2, points = { v(-4, -10), v(17, -16), v(28, -13), v(49, -6) } },
}
for _, road in roads do
   server.terrain.road { tile = "ground1", radius = road.radius, points = road.points }
end
cinema.start()
-- The volleys hang in heavy smoke that lingers and spreads wide.
client.screen.smoke(2.6, 2.25)
camera(-20, -8, 26, 17, 69, 23)
server.time.speed(2)
server.time.resume()
cinema.wait_until(function()
   return server.match.seconds() >= 2
end, 60, "the armies muster")
server.time.pause()
battle_orders()
submit(1, cavalry[1], 12, -4, true)
submit(2, cavalry[2], -12, 9, true)
server.time.speed(3)
server.time.resume()
cinema.wait_until(function()
   return server.match.seconds() >= 6.5
end, 60, "the fronts meet")
server.time.pause()
-- Close on a soldier of the first Scottish line.
local h = assert(client.unit(foot[1][72])).position
submit(1, artillery[1], 2, 5, true)
submit(2, artillery[2], -12, -9, true)
window("close", 0.68, { h.x, h.z, 20, 16, 119, 21 }, { h.x + 2.6, h.z + 0.9, 24, 16, 119, 21 })
server.time.speed(4)
server.time.resume()
cinema.wait_until(function()
   return server.match.seconds() >= 17
end, 60, "the cavalry closes")
server.time.pause()
-- On an Austrian rider of the counter-charge, or where the wing would be
-- once he has fallen.
local rider = client.unit(cavalry[2][48])
local p = if rider then rider.position else v(10, 24)
server.editing.environment(18.48, 0.35, 0.1, 18, 4)
window("counter", 0.76, { p.x, p.z, 34, 18, 230, 23 }, { p.x - 3, p.z - 3, 36, 19, 230, 23 })
submit(1, all(1), 15, 4, true)
submit(2, all(2), -15, -4, true)
server.editing.environment(20.3, 0.28, 0.14, 18, 3)
window("reveal", 0.76, { -3, 1, 69, 17.4, 24, 24 }, { -2, 3, 82, 23, 24, 24 })
return "done"
