--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- A Ukrainian army storms an Ottoman palisade fort on the steppe: serdiuk
-- infantry and Sich Cossack horse against janissaries and Tatar cavalry,
-- nearly three thousand men with guns on both sides. Three shots of the
-- same live battle: close on a janissary in the Ottoman line as the lines
-- meet before the fort, riding with a Cossack of the left wing, and the
-- whole front from above. It shows the Ukrainian and Ottoman units,
-- palisades and a gate. Record it with -c3-record;
-- played on its own, it films nothing.
local cinema = require "@lib/cinema"
local client = require "@engine/client"
local scenario = require "@engine/scenario"
local server = require "@engine/server"
local stage = require "@lib/stage"

-- The film's shots: how long each runs and what it shows.
local shots: { [string]: scenario.C3ScriptShot } = {
   gate = { name = "gate", seconds = 6.8 },
   host = { name = "host", seconds = 6.6 },
   front = { name = "front", seconds = 7.2 },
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
   end, 180, "the battle reaches its cue")
end

-- Films the match live at rate for the shot's length, move placing the
-- camera at each frame from its progress, so the rail covers the shot at
-- any frame rate. The camera settles for a few frames before the shot
-- opens, and the shot runs a little long, so its last frame is drawn
-- before the cut.
local function film(name: string, rate: number, move: (t: number) -> ())
   server.time.pause()
   server.time.speed(rate)
   move(0)
   frames(6)
   local count = scenario.shot(shots[name])
   server.time.resume()
   for i = 0, count + 5 do
      move(clamp(i / count))
      client.time.frame()
   end
   server.time.pause()
   scenario.cut()
end

scenario.play {
   map = {
      generator = "classic",
      size = "normal",
      shape = "land",
      relief = "perfect-plain",
      mines = "poor",
      season = "summer",
      seed = "1621",
   },
   weather_seed = 4711,
   rules = { resources = "millions", cheats = "on", ["start-paused"] = "on" },
   countries = {
      { nation = "ukr", team = 1, color = 0, name = "Zaporizhzhia" },
      { nation = "tur", team = 2, color = 1, name = "Ottoman Crescent" },
   },
}

server.time.pause()
stage.countries { "ukr", "tur" }
client.screen.interface(false)
client.screen.fog(false)
client.screen.markers(false)
server.time.speed(1)
stage.clear_armies()
-- Allies while the armies are placed, so no one fights before the cue.
server.diplomacy.set(1, 2, true)
server.diplomacy.set(2, 1, true)
server.editing.environment(18.86, 1.1, 0.7, 18, 0)

local function clear(x: number, z: number, radius: number)
   for index, id in server.editing.near(v(x, 0, z), radius) do
      if server.exists(id) then
         server.editing.remove(id)
      end
      if index % 12 == 0 then
         frames(1)
      end
   end
end

for x = -106, 106, 14 do
   for z = -78, 78, 14 do
      clear(x, z, 10.2)
      frames(1)
   end
end
-- The Ottoman fort, its gate facing the Ukrainian approach.
stage.building("turcen", 73, 22, { slot = 2 })
local settlement_houses = {}
for _, house in
   {
      { name = "turhou", x = 57, z = 8 },
      { name = "turhou", x = 62, z = 33 },
      { name = "turhou", x = 81, z = 8 },
      { name = "turhou", x = 88, z = 30 },
      { name = "turhou", x = 98, z = 18 },
      { name = "turtow", x = 58, z = 22 },
      { name = "turtow", x = 91, z = 22 },
   }
do
   table.insert(settlement_houses, stage.building(house.name, house.x, house.z, { slot = 2 }))
end
-- A missing piece trims the palisade rather than ending the film: the
-- gate and the pieces that stand still make the fort.
local function wall(name: string, x: number, z: number, slot: number?, facing: number)
   pcall(stage.wall, name, x, z, { slot = slot, facing = facing })
   frames(1)
end
for x = 48, 101, 3 do
   if x < 67 or x > 78 then
      wall("eurswa_02", x, 1, 2, 0)
   end
end
for x = 48, 101, 3 do
   if x < 67 or x > 78 then
      wall("eurswa_02", x, 43, 2, 180)
   end
end
for z = 4, 40, 3 do
   if z < 15 or z > 24 then
      wall("eurswa_02", 45, z, 2, 90)
   end
   wall("eurswa_02", 104, z, 2, 270)
end
wall("eursga_14", 73, 1, 2, 0)

-- The Ukrainian camp behind its own palisade.
stage.building("ukrcen", -84, 9)
for _, house in { { -96, -2 }, { -86, -15 }, { -71, -9 } } do
   pcall(stage.building, "ukrhou", house[1], house[2])
end
for x = -105, -59, 3 do
   wall("eurswa_02", x, -25, nil, 0)
end

-- Lone pines at the edges of the steppe.
for _, tree in
   {
      { -103, 58 },
      { -88, 64 },
      { -61, 58 },
      { -37, 66 },
      { 17, -63 },
      { 29, -70 },
      { 111, -68 },
      { 116, 61 },
      { 42, 59 },
      { -18, 54 },
   }
do
   pcall(stage.scenery, "pine1", tree[1], tree[2])
end

assert(stage.defined("serdiuk", 1), "the Ukrainian serdiuk is available")
local cossack_name = if stage.defined("cossacksichdip", 1) then "cossacksichdip" else "cossacksich"
assert(stage.defined(cossack_name, 1), "the Ukrainian Sich Cossack is available")
assert(stage.defined("jannisary", 2), "the Ottoman janissary is available")
assert(stage.defined("tatar", 2), "the Ottoman Tatar cavalry is available")

local ukrainian_infantry: { number } = {}
local cossacks: { number } = {}
local ottoman_infantry: { number } = {}
local tatars: { number } = {}
local guns: { number } = {}

local function line(
   into: { number },
   name: string,
   count: number,
   x: number,
   z: number,
   columns: number,
   spacing: number,
   facing: number,
   slot: number,
   country: string
)
   local group = stage.units(name, count, x, z, {
      columns = columns,
      spacing = spacing,
      facing = facing,
      slot = slot,
      country = country,
   })
   table.move(group, 1, #group, #into + 1, into)
   frames(1)
end

-- The two armies hold different ground, the Cossack horse held wide for
-- the envelopment.
line(ukrainian_infantry, "serdiuk", 220, 5, -18, 22, 1.02, 90, 1, "ukr")
line(ukrainian_infantry, "serdiuk", 220, 6, 2, 22, 1.02, 90, 1, "ukr")
line(ukrainian_infantry, "serdiuk", 180, 7, 22, 20, 1.02, 90, 1, "ukr")
line(ukrainian_infantry, "serdiuk", 180, 7, 41, 20, 1.02, 90, 1, "ukr")
line(ukrainian_infantry, "serdiuk", 160, 9, -39, 20, 1.02, 90, 1, "ukr")
line(cossacks, cossack_name, 120, -91, -58, 12, 1.42, 50, 1, "ukr")
line(cossacks, cossack_name, 120, -35, 65, 12, 1.42, 130, 1, "ukr")
line(cossacks, cossack_name, 120, -17, -59, 12, 1.42, 35, 1, "ukr")
line(guns, "cannon", 12, -32, 7, 6, 2.8, 90, 1, "eng")
line(guns, "cannon", 12, -30, 34, 6, 2.8, 90, 1, "eng")

line(ottoman_infantry, "jannisary", 220, 33, -13, 22, 1.02, 270, 2, "tur")
line(ottoman_infantry, "jannisary", 220, 32, 5, 22, 1.02, 270, 2, "tur")
line(ottoman_infantry, "jannisary", 200, 33, 23, 20, 1.02, 270, 2, "tur")
line(ottoman_infantry, "jannisary", 180, 33, 39, 20, 1.02, 270, 2, "tur")
line(ottoman_infantry, "jannisary", 140, 28, 52, 14, 1.02, 250, 2, "tur")
line(tatars, "tatar", 120, 25, -57, 12, 1.42, 315, 2, "tur")
line(tatars, "tatar", 120, 31, 66, 12, 1.42, 225, 2, "tur")
line(tatars, "tatar", 120, 107, -5, 12, 1.42, 270, 2, "tur")
line(guns, "cannon", 12, 29, 0, 6, 2.8, 270, 2, "eng")
line(guns, "cannon", 12, 30, 34, 6, 2.8, 270, 2, "eng")

server.time.pause()

-- Orders a group in chunks, as large selections are sent, so every unit
-- gets its order.
local function issue(units: { number }, slot: number, target: vector, attack: boolean)
   local living = stage.alive(units)
   for first = 1, #living, 96 do
      local chunk = {}
      for index = first, math.min(first + 95, #living) do
         table.insert(chunk, living[index])
      end
      local why =
         server.submit(slot, { move = { unit_ids = chunk, to = target, attack_move = attack } })
      assert(not why, tostring(why))
      client.time.frame()
   end
end

stage.hold_fire(stage.all(ukrainian_infantry, cossacks, guns, ottoman_infantry, tatars))

-- A fixed seed, so every recording plants the same trees.
local seed = 2479
local function random(): number
   seed = seed * 16807 % 2147483647
   return seed / 2147483647
end
local trees = { "oak1", "leaftree2", "pine1", "burch1", "pine3", "oak3" }
local function grove(x: number, z: number, radius: number, count: number)
   for i = 1, count do
      local a, r = random() * 6.28, math.sqrt(random()) * radius
      -- A tree that does not fit is left out.
      pcall(stage.scenery, trees[i % 6 + 1], x + r * math.cos(a), z + r * math.sin(a))
      if i % 5 == 0 then
         frames(1)
      end
   end
end
for _, p in
   {
      { 68, 48, 9, 37 },
      { 83, 53, 10, 41 },
      { 88, 39, 4, 10 },
      { 73, -8, 6, 16 },
      { 49, -35, 12, 50 },
      { -24, -42, 7, 23 },
      { 13, -42, 7, 19 },
      { -14, 32, 8, 21 },
      { 41, 47, 3, 6 },
      { 64, 13, 3, 4 },
      { 53, 28, 2.4, 4 },
      { 50, -14, 10, 22 },
      { 50, 47, 10, 26 },
      { 46, -28, 8, 19 },
      { 15, 57, 9, 23 },
      { 44, 39, 4, 8 },
   }
do
   grove(p[1], p[2], p[3], p[4])
end
-- The roads through the scene: each the radius of the brush that
-- paints it and the points it runs through.
local roads: { { radius: number, points: { vector } } } = {
   {
      radius = 1.5,
      points = {
         v(-17, 0, -11),
         v(0, 0, -7),
         v(14, 0, 2),
         v(23, 0, 9),
         v(36, 0, 16),
         v(52, 0, 19),
         v(66, 0, 21),
         v(75, 0, 25),
         v(90, 0, 25),
      },
   },
   {
      radius = 1.16,
      points = { v(47, 0, 20), v(53, 0, 27), v(73, 0, 35), v(87, 0, 27), v(94, 0, 15) },
   },
   { radius = 1.3, points = { v(36, 0, 16), v(35, 0, 4), v(43, 0, -15), v(51, 0, -25) } },
}
for _, road in roads do
   server.terrain.road { tile = "ground1", radius = road.radius, points = road.points }
end
cinema.start()
-- The volleys hang in heavy smoke that lingers and spreads wide.
client.screen.smoke(2.5, 2.05)
aim(25, 11, 45, 19, 45, 24)
server.time.resume()
server.time.speed(4)
ready(2)
server.time.pause()
issue(ukrainian_infantry, 1, v(38, 0, 9), true)
issue(ottoman_infantry, 2, v(7, 0, 6), true)
issue(cossacks, 1, v(23, 0, 10), true)
issue(tatars, 2, v(-8, 0, -15), true)
-- The horse opens the fight; the fort's houses burn low.
stage.open_fire(stage.all(cossacks, tatars))
for _, id in settlement_houses do
   if server.exists(id) then
      server.editing.health(id, 440, 2800)
   end
end
server.time.resume()
ready(6)
server.time.pause()
stage.open_fire(stage.all(ukrainian_infantry, ottoman_infantry, guns))
server.time.resume()
ready(7.5)
server.time.pause()

-- A janissary in the middle of the Ottoman line, its height fixed so
-- the camera does not bob with the ground.
local janissary = assert(client.unit(ottoman_infantry[372])).position
local eye_level = client.terrain.surface(janissary) + 0.81
film("gate", 0.68, function(t)
   local f = ease(t)
   aim(janissary.x - 1.6 * f, janissary.z + 0.9 * f, 21 + 6 * f, 15 + 2 * f, 59, 21, eye_level)
end)
local rider = cossacks[289]
local start = assert(client.unit(rider)).position
film("host", 0.72, function(t)
   local f = ease(t)
   local seen = client.unit(rider)
   local at = if seen then seen.position else start
   aim(at.x, at.z, 24 + 2.2 * f, 18, 142, 22, 0.86)
end)
film("front", 0.83, function(t)
   local f = ease(t)
   aim(21 + 2 * f, 8, 61 + 7 * f, 21 + 2 * f, 68, 24, 1)
end)
return "done"
