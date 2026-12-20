--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Twenty thousand soldiers meet on an open plain: ten thousand English and
-- ten thousand Austrian, in lines of musketeers, pikemen and grenadiers,
-- squads with officers and drummers, horse on both flanks and guns behind.
-- The camera pulls back from the first volleys until both hosts fill the
-- frame. It is played live, so it shows the simulation keeping up with a
-- battle of this size, not a replay of one. Record it with -c3-record; played on its own, it films nothing.
local cinema = require "@lib/cinema"
local client = require "@engine/client"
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
      relief = "perfect-plain",
      mines = "rich",
      season = "summer",
      seed = "8142",
   },
   weather_seed = 7814,
   rules = { resources = "millions", cheats = "on", ["start-paused"] = "on" },
   countries = {
      { nation = "eng", team = 1, color = 0, name = "Western Host" },
      { nation = "aus", team = 2, color = 1, name = "Eastern Host" },
   },
}

server.time.pause()
stage.countries { "eng", "aus" }
client.screen.interface(false)
client.screen.fog(false)
client.screen.markers(false)
server.time.speed(1)
stage.clear_armies()
server.diplomacy.set(1, 2, false)
server.diplomacy.set(2, 1, false)
server.editing.environment(18.35, 0.92, 0.48, 18, 0)

local function clear(x: number, z: number, radius: number)
   for index, id in server.editing.near(v(x, z), radius) do
      if server.exists(id) then
         server.editing.remove(id)
      end
      if index % 12 == 0 then
         frames(1)
      end
   end
end

-- Open a central basin for the meeting while the generated map keeps its
-- outer tree belts, relief and water features.
for x = -106, 106, 14 do
   for z = -70, 70, 14 do
      clear(x, z, 10.1)
      frames(1)
   end
end

for _, building in
   {
      { name = "engcen", x = -112, z = -46, slot = 1 },
      { name = "auscen", x = 112, z = 46, slot = 2 },
      { name = "engbar", x = -101, z = -34, slot = 1 },
      { name = "engbar", x = -101, z = -58, slot = 1 },
      { name = "ausbar", x = 101, z = 34, slot = 2 },
      { name = "ausbar", x = 101, z = 58, slot = 2 },
      { name = "engbla", x = -88, z = -48, slot = 1 },
      { name = "ausbla", x = 88, z = 48, slot = 2 },
      { name = "engaca", x = -95, z = -45, slot = 1 },
      { name = "ausaca", x = 95, z = 45, slot = 2 },
   }
do
   pcall(stage.building, building.name, building.x, building.z, { slot = building.slot })
   frames(1)
end

-- A fixed seed, so every recording stages the same field.
local randomState = 1414
local function random(): number
   randomState = (randomState * 48271) % 2147483647
   return randomState / 2147483647
end

local trees = { "oak1", "leaftree2", "pine1", "burch1", "pine3", "oak3", "fir2" }
for index = 1, 320 do
   local side = index % 4
   local x = side == 0 and -118 + random() * 18
      or side == 1 and 100 + random() * 18
      or -105 + random() * 210
   local z = side == 2 and -84 + random() * 16
      or side == 3 and 68 + random() * 16
      or -64 + random() * 128
   if not server.terrain.water(v(x, z)) then
      pcall(stage.scenery, trees[(index - 1) % #trees + 1], x, z)
   end
   if index % 8 == 0 then
      frames(1)
   end
end

-- Hamlets at the field's edges, each a mill among three houses.
for _, spec in
   { { -87, 74 }, { -70, 78 }, { 99, -76 }, { 106, 66 }, { -105, 6 }, { 83, 75 }, { 109, -58 } }
do
   local country = if spec[1] < 0 then "eng" else "aus"
   for _, place in
      {
         { x = 0, z = 0, mill = false },
         { x = 7, z = 1, mill = true },
         { x = -6, z = -3, mill = false },
         { x = 4, z = -6, mill = false },
      }
   do
      local name = if place.mill then "eurmil" else country .. "hou"
      pcall(
         stage.building,
         name,
         spec[1] + place.x,
         spec[2] + place.z,
         { slot = if spec[1] < 0 then 1 else 2 }
      )
      frames(1)
   end
end

type Regiment = { side: number, ids: { number }, goal: vector }
local armies: { { number } } = { {}, {} }
local regiments: { Regiment } = {}
local function register(side: number, ids: { number }, goal: vector)
   stage.verify(ids, #ids, side)
   table.move(ids, 1, #ids, #armies[side] + 1, armies[side])
   table.insert(regiments, { side = side, ids = ids, goal = goal })
end

for side = 1, 2 do
   local country = if side == 1 then "eng" else "aus"
   local a = if side == 1 then -1 else 1
   local facing = if side == 1 then 90 else 270
   local musket = if side == 1 then "musketeer" else "musketeeraus"
   -- Eight rows of six echelons, each bent and spaced a little apart, so
   -- the lines read as an army and not a grid.
   for row = 0, 7 do
      local z = -71 + 20 * row + random() * 2
      for echelon = 0, 5 do
         local x = a
            * (
               10.7
               + echelon * 15.25
               + 4.2 * math.sin(row * 0.78 + side * 0.53)
               + math.min(echelon, 2) * 2.65 * math.sin(row * 1.95 + echelon * 0.8 + side)
               + random() * 2.2
            )
         local drift = 3.1 * math.sin(row * 0.54 + 1.23 * echelon + side * 0.55)
         local angle = facing
            + math.sin(row * 1.7 + side + echelon * 0.35) * 12
            + random() * 9
            - 4.5
         local role = (row + echelon) % 4
         local troop = if echelon == 0
            then musket
            elseif role == 1 then "pikeman"
            elseif role == 2 then "grenadier"
            else musket
         local ids
         if echelon == 2 or echelon == 4 then
            ids = stage.squad(
               "officer",
               "drummer",
               if role < 2 then "pikeman" else musket,
               196,
               x,
               z + drift,
               { slot = side, facing = angle, country = country }
            )
         else
            local columns = if echelon <= 1
               then 24 + row % 3
               elseif echelon == 5 then 11 + row % 5
               elseif row % 2 == 1 then 27
               else 18
            ids = stage.units(
               troop,
               192,
               x,
               z + drift,
               { slot = side, columns = columns, facing = angle, spacing = 0.79, country = country }
            )
         end
         register(
            side,
            ids,
            v(-a * (4 + random() * 8), z + drift * 1.6 + math.sin(echelon + side) * 4)
         )
      end
      frames(2)
   end
   for i = 0, 3 do
      local flank = if i < 2 then -1 else 1
      local horse = if i % 2 == 0
         then "hussarhun"
         else (if side == 1 then "dragoon18" else "cuirassier")
      local riders = stage.units(horse, 152, a * (24 + 23 * (i % 2)), flank * (89 + 1.5 * side), {
         slot = side,
         country = "aus",
         columns = 16,
         spacing = 1.38,
         facing = facing + flank * a * 11,
      })
      register(side, riders, v(-a * 22, flank * (64 + i * 3)))
      local guns = stage.units(
         if i % 2 == 0 then "cannon" else "mortar",
         20,
         a * (31 + (i % 2) * 37),
         flank * 80,
         { slot = side, country = "eng", columns = 4, facing = facing, spacing = 2.35 }
      )
      register(side, guns, v(a * 12, flank * (72 - i * 6)))
   end
   assert(#armies[side] == 10000, `each host musters ten thousand, side {side} has {#armies[side]}`)
end

-- The camera's pull back, from 0 to 1.
local function rail(t: number)
   local f = smooth(t)
   local distance = 83 + 65 * f
   local yaw = 14 + 6 * f
   local pitch = 17.7 + 4.5 * f
   local heading, down = math.rad(yaw), math.rad(pitch)
   local back = distance * math.cos(down)
   client.camera.set {
      x = -4 + 9 * f - back * math.sin(heading),
      z = -12 + 15 * f - back * math.cos(heading),
      height = distance * math.sin(down) + 0.85,
      heading = yaw,
      pitch = pitch,
      focal = focal(28 + 4 * f),
   }
end
-- The roads through the scene: each the radius of the brush that
-- paints it and the points it runs through.
local roads: { { radius: number, points: { vector } } } = {
   {
      radius = 1.37,
      points = {
         v(-128, -52),
         v(-95, -42),
         v(-56, -39),
         v(-17, -43),
         v(7, -38),
         v(48, -42),
         v(97, -47),
         v(123, -57),
      },
   },
   {
      radius = 1.3,
      points = { v(-99, 77), v(-71, 62), v(-41, 53), v(4, 50), v(45, 54), v(76, 45), v(103, 30) },
   },
   {
      radius = 1.1,
      points = { v(-13, -99), v(-9, -68), v(-6, -37), v(-11, 0), v(1, 25), v(5, 49), v(12, 77) },
   },
}
for _, road in roads do
   server.terrain.road { tile = "ground1", radius = road.radius, points = road.points }
end
cinema.start()
-- The volleys hang in heavy smoke that lingers and spreads wide.
client.screen.smoke(2.65, 2.2)
rail(0)
frames(12)
server.diplomacy.set(1, 2, true)
server.diplomacy.set(2, 1, true)
for index, regiment in regiments do
   for first = 1, #regiment.ids, 160 do
      local part = table.move(regiment.ids, first, math.min(first + 159, #regiment.ids), 1, {})
      local refused = server.submit(
         regiment.side,
         { move = { unit_ids = part, to = regiment.goal, attack_move = true } }
      )
      assert(not refused, tostring(refused))
   end
   if index % 3 == 0 then
      frames(1)
   end
end
server.time.speed(1)
server.time.resume()
cinema.wait_until(function()
   return server.match.seconds() >= 7.0
end, 180, "the first volleys")
server.time.pause()
frames(12)
local count = scenario.shot { name = "muster", seconds = 14.63 }
-- The rail counts sixty steps a second whatever the video's rate, so the
-- shot frames alike at any rate.
local scale = 878 / count
server.time.resume()
for frame = 0, count + 13 do
   rail(frame * scale / 840)
   client.time.frame()
end
server.time.pause()
scenario.cut()
return "done"
