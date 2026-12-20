--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- A steppe battle before an Ottoman palanka: Ukrainian serdiuks and Ottoman
-- janissaries advance in long lines while loose bands of Sich Cossacks
-- wheel round the flank into the Tatar horse. The first shot rides low
-- beside the Cossacks as they charge, the second turns to watch the two
-- wings meet. It shows thousands of soldiers fighting at once, and loose
-- horsemen that ride as bands rather than blocks. Record it with -c3-record; played on its own, it films nothing.
local cinema = require "@lib/cinema"
local client = require "@engine/client"
local scenario = require "@engine/scenario"
local server = require "@engine/server"
local stage = require "@lib/stage"

-- The film's shots: how long each runs and what it shows.
local shots: { [string]: scenario.C3ScriptShot } = {
   charge = { name = "charge", seconds = 6.1 },
   meet = { name = "meet", seconds = 5.8 },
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

-- Films the live match at rate for the shot's length, move placing the
-- camera at each frame's eased progress, so the rail covers the shot at
-- any frame rate. The camera settles for a few
-- frames before the shot opens, and the shot runs a little long, so
-- its last frame is drawn before the cut.
local function live(name: string, rate: number, move: (t: number) -> ())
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
-- At peace while the armies are placed, so no one fires early.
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
-- The Ottoman palanka and its Cossack-facing approach.
stage.building("turcen", 73, 22, { slot = 2 })
local settlementHouses = {}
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
   table.insert(settlementHouses, stage.building(house.name, house.x, house.z, { slot = 2 }))
end
-- Some installs omit a decorative wall variation. A missing piece should
-- trim the palanka, not abort the shot; the gate and the surviving pieces
-- still give the settlement its defensive silhouette.
local function wall(name: string, x: number, z: number, placing: stage.Placing)
   pcall(stage.wall, name, x, z, placing)
   frames(1)
end
for x = 48, 101, 3 do
   if x < 67 or x > 78 then
      wall("eurswa_02", x, 1, { slot = 2, facing = 0 })
   end
end
for x = 48, 101, 3 do
   if x < 67 or x > 78 then
      wall("eurswa_02", x, 43, { slot = 2, facing = 180 })
   end
end
for z = 4, 40, 3 do
   if z < 15 or z > 24 then
      wall("eurswa_02", 45, z, { slot = 2, facing = 90 })
   end
   wall("eurswa_02", 104, z, { slot = 2, facing = 270 })
end
wall("eursga_14", 73, 1, { slot = 2, facing = 0 })

-- Ukrainian camp: the town centre, low houses and a timber edge behind the
-- infantry. The two country-specific buildings make the side unmistakable.
stage.building("ukrcen", -84, 9)
for _, house in
   {
      { name = "ukrhou", x = -96, z = -2 },
      { name = "ukrhou", x = -86, z = -15 },
      { name = "ukrhou", x = -71, z = -9 },
   }
do
   pcall(stage.building, house.name, house.x, house.z)
end
for x = -105, -59, 3 do
   wall("eurswa_02", x, -25, { facing = 0 })
end

-- A few lone pines frame the settlement without making an empty test map.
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

assert(stage.defined("serdiuk", 1), "the Ukrainian serdiuk is not available")
local cossackName = if stage.defined("cossacksichdip", 1) then "cossacksichdip" else "cossacksich"
assert(stage.defined(cossackName, 1), "the Ukrainian Sich Cossack is not available")
assert(stage.defined("jannisary", 2), "the Ottoman janissary is not available")
assert(stage.defined("tatar", 2), "the Ottoman Tatar cavalry is not available")

local ukrainianInfantry: { number } = {}
local cossacks: { number } = {}
local ottomanInfantry: { number } = {}
local tatars: { number } = {}
local guns: { number } = {}

local function add(destination: { number }, source: { number })
   table.move(source, 1, #source, #destination + 1, destination)
end

local function line(
   destination: { number },
   name: string,
   count: number,
   x: number,
   z: number,
   columns: number,
   spacing: number,
   facing: number,
   slot: number,
   country: string?
)
   local group = stage.units(name, count, x, z, {
      columns = columns,
      spacing = spacing,
      facing = facing,
      slot = slot,
      country = country,
   })
   add(destination, group)
   frames(1)
end

-- Distinct lines rather than duplicated blocks: the two armies occupy different
-- ground, with the Cossack horse held wide for the later envelopment.
line(ukrainianInfantry, "serdiuk", 220, 5, -18, 22, 1.02, 90, 1, "ukr")
line(ukrainianInfantry, "serdiuk", 220, 6, 2, 22, 1.02, 90, 1, "ukr")
line(ukrainianInfantry, "serdiuk", 180, 7, 22, 20, 1.02, 90, 1, "ukr")
line(ukrainianInfantry, "serdiuk", 180, 7, 41, 20, 1.02, 90, 1, "ukr")
line(ukrainianInfantry, "serdiuk", 160, 9, -39, 20, 1.02, 90, 1, "ukr")
line(cossacks, cossackName, 120, -91, -58, 12, 1.42, 50, 1, "ukr")
line(cossacks, cossackName, 120, -35, 65, 12, 1.42, 130, 1, "ukr")

-- Loose Cossack bands, each scattered about its point with a fixed
-- seed, so they ride as horsemen do and not as a drilled block.
local squadrons: { { number } } = {}
local seed = 5183
local function random(): number
   seed = seed * 16807 % 2147483647
   return seed / 2147483647
end
for _, p in
   {
      { -10, -49, 17, 28, 5, 4 },
      { -19, -45, 15, 37, 5, 3 },
      { -22, -53, 21, 30, 7, 5 },
      { -6, -60, 14, 24, 4, 4 },
      { -29, -47, 18, 48, 5, 5 },
      { -12, -68, 23, 29, 6, 6 },
      { -31, -57, 12, 42, 4, 4 },
   }
do
   local band = {}
   for i = 1, p[3] do
      local x = p[1] + (random() - 0.5) * p[5] * 1.57
      local z = p[2] + (random() - 0.5) * p[6] * 1.58
      local id = stage.unit(
         cossackName,
         x,
         z,
         { country = "ukr", slot = 1, facing = p[4] + random() * 18 - 9 }
      )
      table.insert(band, id)
      table.insert(cossacks, id)
      if i % 7 == 0 then
         frames(1)
      end
   end
   table.insert(squadrons, band)
end
line(guns, "cannon", 12, -32, 7, 6, 2.8, 90, 1, "eng")
line(guns, "cannon", 12, -30, 34, 6, 2.8, 90, 1, "eng")

line(ottomanInfantry, "jannisary", 220, 33, -13, 22, 1.02, 270, 2, "tur")
line(ottomanInfantry, "jannisary", 220, 32, 5, 22, 1.02, 270, 2, "tur")
line(ottomanInfantry, "jannisary", 200, 33, 23, 20, 1.02, 270, 2, "tur")
line(ottomanInfantry, "jannisary", 180, 33, 39, 20, 1.02, 270, 2, "tur")
line(ottomanInfantry, "jannisary", 140, 28, 52, 14, 1.02, 250, 2, "tur")
line(tatars, "tatar", 120, 25, -57, 12, 1.42, 315, 2, "tur")
line(tatars, "tatar", 120, 31, 66, 12, 1.42, 225, 2, "tur")
line(tatars, "tatar", 120, 107, -5, 12, 1.42, 270, 2, "tur")
line(guns, "cannon", 12, 29, 0, 6, 2.8, 270, 2, "eng")
line(guns, "cannon", 12, 30, 34, 6, 2.8, 270, 2, "eng")

server.time.pause()

-- Orders go in parts of at most 96 units, a frame apart.
local function issue(units: { number }, slot: number, target: vector, attack: boolean)
   local living = stage.alive(units)
   for first = 1, #living, 96 do
      local chunk = table.move(living, first, math.min(first + 95, #living), 1, {})
      local why =
         server.submit(slot, { move = { unit_ids = chunk, to = target, attack_move = attack } })
      assert(not why, tostring(why))
      client.time.frame()
   end
end

local ukrainianLine = stage.all(ukrainianInfantry, cossacks, guns)
local ottomanLine = stage.all(ottomanInfantry, tatars, guns)
stage.hold_fire(stage.all(ukrainianLine, ottomanLine))

-- A fixed seed, so every recording plants the same trees.
local treeSeed = 2479
local function treeRandom(): number
   treeSeed = treeSeed * 16807 % 2147483647
   return treeSeed / 2147483647
end
local trees = { "oak1", "leaftree2", "pine1", "burch1", "pine3", "oak3" }
local function grove(x: number, z: number, radius: number, count: number)
   for i = 1, count do
      local a, r = treeRandom() * 6.28, math.sqrt(treeRandom()) * radius
      pcall(stage.scenery, trees[i % 6 + 1], x + r * math.cos(a), z + r * math.sin(a))
      if i % 5 == 0 then
         frames(1)
      end
   end
end
for _, p in
   {
      { -36, -40, 6, 12 },
      { -28, -32, 7, 22 },
      { -14, -35, 3.8, 7 },
      { -18, -58, 3.3, 6 },
      { -12, -21, 4, 10 },
      { 15, -49, 6, 17 },
      { -1, -61, 4, 10 },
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
cinema.start()
aim(25, 11, 45, 19, 45, 24)
server.time.resume()
server.time.speed(4)
ready(2)
server.time.pause()
issue(ukrainianInfantry, 1, v(38, 0, 9), true)
issue(ottomanInfantry, 2, v(7, 0, 6), true)
issue(table.move(cossacks, 1, 120, 1, {}), 1, v(27, 0, -12), true)
issue(table.move(cossacks, 121, 240, 1, {}), 1, v(14, 0, 19), true)
-- The bands wheel in one after another, so the flank swings round.
local function wheel(i: number, x: number, z: number)
   issue(squadrons[i], 1, v(x, 0, z), true)
end
wheel(1, 28, 7)
wheel(2, 20, 18)
wheel(4, 30, -21)
wheel(5, 22, -9)
issue(tatars, 2, v(-8, 0, -15), true)
-- The horse fights first; the lines hold their fire until they close.
stage.open_fire(stage.all(cossacks, tatars))
-- The palanka's houses stand battered, so the fight looks long under way.
for _, id in settlementHouses do
   if server.exists(id) then
      server.editing.health(id, 440, 2800)
   end
end
server.time.resume()
ready(3.75)
wheel(3, 25, -5)
wheel(6, 23, -22)
wheel(7, 19, 11)
ready(6)
server.time.pause()
stage.open_fire(stage.all(ukrainianInfantry, ottomanInfantry, guns))
server.time.resume()
ready(7.5)
server.time.pause()
-- A few riders across the wheeling bands, followed as the flank.
local flank = { squadrons[1][11], squadrons[2][7], squadrons[3][9], squadrons[5][6] }
local p = stage.centre(stage.alive(flank)) or v(-5, 0, -30)
live("charge", 0.85, function(t)
   local f = ease(t)
   aim(p.x + 1.6 + 4.5 * f, p.z + 2.6 + 6.1 * f, 24 + 2.2 * f, 15.4 + 1.5 * f, 127, 23, 0.81)
end)
live("meet", 0.85, function(t)
   local f = ease(t)
   aim(p.x + 10 + 2 * f, p.z + 15 + 3 * f, 38 + 2 * f, 17, 97, 23, 1.1)
end)
return "done"
