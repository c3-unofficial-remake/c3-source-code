--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- A pitched battle across a river in the evening: more than four thousand
-- English and Austrian soldiers in lines and squares, with hussars on the
-- wings and batteries in front, close across the river while two houses of
-- the Austrian village burn behind them. It shows formed squads of the
-- game's full size fighting at once, so the script checks that every squad
-- formed in the shape it asked for before it films. The camera holds low
-- across the river and lifts slowly as the lines meet. Record it with
-- -c3-record; played on its own, it films nothing.
local cinema = require "@lib/cinema"
local client = require "@engine/client"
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
      shape = "rivers",
      season = "summer",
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
server.diplomacy.set(1, 2, false)
server.diplomacy.set(2, 1, false)
server.editing.environment(18.15, 0.85, 0.39, 18, 0)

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
for x = -136, 8, 12 do
   for z = -3, 110, 12 do
      clear(x, z, 9.3)
      frames(1)
   end
end
local function town(name: string, x: number, z: number, slot: number?): number
   local id = stage.building(name, x, z, { slot = slot or 1 })
   frames(1)
   return id
end
town("engcen", -134, 28)
town("auscen", -103, 90, 2)
town("eurmil", -89, 89, 2)
town("eurmil", -128, 19)
town("ausbla", -95, 81, 2)
for _, h in
   {
      { -78, 85 },
      { -84, 80 },
      { -98, 90 },
      { -109, 85 },
      { -89, 77 },
      { -103, 79 },
      { -117, 86 },
      { -110, 95 },
      { -98, 97 },
      { -95, 101 },
      { -119, 95 },
      { -123, 82 },
      { -111, 73 },
   }
do
   town("aushou", h[1], h[2], 2)
end
town("aushou", -41, 69, 2)
town("aushou", -35, 77, 2)
town("eurmil", -28, 76, 2)
local fires = { town("aushou", -76, 79, 2), town("aushou", -90, 72, 2) }

-- A fixed seed, so every recording plants the same trees.
local seed = 442
local function random(): number
   seed = seed * 16807 % 2147483647
   return seed / 2147483647
end
local trees = {
   "oak1",
   "oak2",
   "leaftree2",
   "pine1",
   "burch1",
   "pine3",
   "spruce1",
   "fir2",
   "pine4",
   "pine1",
   "oak3",
}
local function wood(x: number, z: number, radius: number, count: number)
   for i = 1, count do
      local a, r = random() * 6.28, math.sqrt(random()) * radius
      local px, pz = x + r * math.cos(a), z + r * math.sin(a)
      -- Neither in the river nor on its sunken banks; a tree that does
      -- not fit among the houses is left out.
      if
         not server.terrain.water(v(px, 0, pz)) and server.terrain.height(v(px, 0, pz)) >= -0.005
      then
         pcall(stage.scenery, trees[(i + math.floor(random() * #trees)) % #trees + 1], px, pz)
      end
      if i % 5 == 0 then
         frames(1)
      end
   end
end
for _, c in
   {
      { -77, 114, 10, 43 },
      { -90, 121, 12, 56 },
      { -43, 103, 10, 38 },
      { -36, 132, 11, 45 },
      { -24, 117, 10, 45 },
      { -13, 115, 10, 42 },
      { -8, 86, 8, 36 },
      { -51, 25, 2.4, 6 },
      { -43, 31, 2, 4 },
      { -38, 10, 3.8, 11 },
      { -42, 69, 2.8, 6 },
      { -37, 72, 3, 7 },
      { -85, 85, 2.5, 4 },
      { -100, 83, 2.6, 4 },
      { -130, 42, 10, 40 },
      { -122, 28, 5, 12 },
      { -116, 51, 7, 18 },
      { -113, 80, 3, 7 },
      { -110, 65, 5, 17 },
      { -125, 89, 8, 34 },
      { -96, 107, 9, 38 },
      { -88, 97, 5, 15 },
      { -82, 88, 3, 6 },
      { -75, 82, 3, 5 },
      { -71, 74, 3, 7 },
      { -67, 70, 2, 4 },
      { -68, 70, 3, 9 },
      { -59, 77, 4, 9 },
      { -61, 29, 2.7, 6 },
      { -69, 15, 4, 8 },
      { -73, 5, 8, 25 },
      { -46, 22, 4, 13 },
      { -45, 12, 4, 11 },
      { -36, 4, 6, 18 },
      { -26, 9, 3, 9 },
      { -17, 21, 6, 22 },
      { -20, 62, 4, 9 },
      { -15, 68, 6, 19 },
      { -31, 76, 6, 21 },
      { -37, 77, 4, 14 },
      { -43, 66, 2.4, 6 },
      { -41, 69, 2, 3 },
      { -44, 39, 2.6, 6 },
      { -12, 32, 8, 22 },
      { -8, 43, 6, 19 },
      { -15, 80, 5, 15 },
      { -55, 100, 10, 39 },
      { -71, 114, 10, 45 },
      { -80, 107, 9, 32 },
      { -48, 116, 8, 32 },
      { -34, 105, 14, 55 },
      { -20, 94, 12, 60 },
      { -99, 102, 8, 26 },
      { -113, 101, 12, 43 },
      { -63, 68, 2, 4 },
      { -59, 71, 2.1, 5 },
      { -62, 69, 2.5, 3 },
      { -94, 86, 2.3, 5 },
      { -103, 75, 2, 4 },
      { -77, 86, 2.1, 4 },
      { -88, 83, 2, 4 },
      { -84, 74, 2, 3 },
   }
do
   wood(c[1], c[2], c[3], c[4])
end

type Rank = {
   list: { number },
   officer: number,
   side: number,
   x: number,
   z: number,
   angle: number,
   kind: string,
   label: string,
   member: { number },
}

local ranks: { Rank } = {}
local armies: { { number } } = { {}, {} }
local horse: { { { number } } } = { {}, {} }
local battery: { { { number } } } = { {}, {} }
local function collect(side: number, group: { number })
   table.move(group, 1, #group, #armies[side] + 1, armies[side])
end
-- A squad of an officer, a drummer and count musketeers ("m") or
-- pikemen ("p"), formed in the named shape of its size.
local function regiment(
   side: number,
   kind: string,
   count: number,
   line: string,
   x: number,
   z: number,
   angle: number
)
   local unit = if kind == "p" then "pikeman" elseif side == 1 then "musketeer" else "musketeeraus"
   local options = { slot = side, facing = angle, spacing = 0.89 }
   local list = { stage.unit("officer", x, z, options), stage.unit("drummer", x + 1, z, options) }
   local troop = stage.units(unit, count, x, z, options)
   table.move(troop, 1, #troop, 3, list)
   local label = line .. tostring(count)
   local formation: number? = nil
   for _, f in server.catalog.formations(assert(server.unit(list[1])).definition) do
      if f.name == label then
         formation = f.id
      end
   end
   local country = if side == 1 then "eng" else "aus"
   local why = server.submit(side, {
      create_squad = {
         officer_id = list[1],
         formation = assert(formation, label),
         troop = country .. "/" .. unit,
      },
   })
   assert(not why, tostring(why))
   stage.verify(list, count + 2, side)
   table.insert(ranks, {
      list = list,
      officer = list[1],
      side = side,
      x = x,
      z = z,
      angle = angle,
      kind = kind,
      label = label,
      member = {},
   })
   collect(side, list)
   frames(1)
end
regiment(1, "m", 196, "LINE", -78, 32, 5)
regiment(1, "p", 120, "KARE", -66, 38, -8)
regiment(1, "m", 196, "LINE", -106, 37, 22)
regiment(1, "p", 196, "SQUARE", -98, 23, 20)
regiment(1, "p", 196, "KARE", -78, 16, 6)
regiment(1, "m", 196, "LINE", -117, 20, 24)
regiment(1, "m", 120, "LINE", -29, 29, -24)
regiment(1, "p", 196, "SQUARE", -95, 5, 12)
regiment(1, "p", 196, "SQUARE", -114, 6, 8)
regiment(1, "m", 72, "LINE", -66, 23, -12)
regiment(1, "p", 72, "KARE", -37, 17, -16)
regiment(2, "m", 196, "LINE", -81, 60, 182)
regiment(2, "p", 196, "KARE", -100, 56, 158)
regiment(2, "m", 120, "LINE", -30, 56, 212)
regiment(2, "p", 196, "SQUARE", -83, 71, 196)
regiment(2, "m", 196, "LINE", -118, 53, 156)
regiment(2, "m", 196, "LINE", -99, 68, 163)
regiment(2, "p", 196, "KARE", -31, 68, 195)
regiment(2, "p", 196, "SQUARE", -120, 69, 154)
regiment(2, "p", 120, "SQUARE", -136, 63, 137)
regiment(2, "m", 72, "LINE", -130, 77, 136)
regiment(2, "p", 72, "KARE", -13, 59, 208)

-- Hussar squadrons as x, z, count, columns and turn from the side's
-- front; batteries as x, z and guns.
local cavalry = {
   { { -64, 28, 98, 14, -4 }, { -96, 10, 84, 12, 28 }, { -24, 12, 70, 10, -32 } },
   { { -65, 61, 98, 14, 15 }, { -109, 71, 84, 12, -27 }, { -19, 51, 70, 10, 33 } },
}
local guns = {
   { { -86, 30, 6 }, { -64, 16, 5 }, { -34, 23, 7 } },
   { { -83, 63, 6 }, { -68, 68, 5 }, { -28, 62, 7 } },
}
for side = 1, 2 do
   local front = if side == 1 then 0 else 180
   for _, h in cavalry[side] do
      local group = stage.units(
         "hussarhun",
         h[3],
         h[1],
         h[2],
         { country = "aus", slot = side, columns = h[4], spacing = 1.38, facing = front + h[5] }
      )
      table.insert(horse[side], group)
      collect(side, group)
   end
   for _, g in guns[side] do
      local group = stage.units(
         "cannon",
         g[3],
         g[1],
         g[2],
         { country = "eng", slot = side, columns = g[3], spacing = 2.8, facing = front }
      )
      table.insert(battery[side], group)
      collect(side, group)
   end
   stage.verify(armies[side], 2048, side)
   frames(1)
end
local function go(list: { number }, side: number, x: number, z: number, attack: boolean)
   local why =
      server.submit(side, { move = { unit_ids = list, to = v(x, 0, z), attack_move = attack } })
   assert(not why, tostring(why))
end
local function ready(seconds: number)
   cinema.wait_until(function()
      return server.match.seconds() >= seconds
   end, 100, "the battle reaches its cue")
end
-- The roads through the scene: each the radius of the brush that
-- paints it and the points it runs through.
local roads: { { radius: number, points: { vector } } } = {
   {
      radius = 1.65,
      points = {
         v(-116, 0, 13),
         v(-104, 0, 24),
         v(-95, 0, 30),
         v(-84, 0, 39),
         v(-78, 0, 51),
         v(-82, 0, 62),
         v(-92, 0, 71),
         v(-96, 0, 77),
         v(-102, 0, 85),
         v(-117, 0, 90),
      },
   },
   { radius = 1.3, points = { v(-97, 0, 77), v(-88, 0, 81), v(-79, 0, 82) } },
   {
      radius = 1.1,
      points = {
         v(-78, 0, 51),
         v(-68, 0, 55),
         v(-60, 0, 57),
         v(-51, 0, 58),
         v(-42, 0, 58),
         v(-36, 0, 53),
         v(-30, 0, 39),
         v(-19, 0, 30),
      },
   },
}
for _, road in roads do
   server.terrain.road { tile = "ground1", radius = road.radius, points = road.points }
end
cinema.start()
-- The volleys hang in heavy smoke that lingers and spreads wide.
client.screen.smoke(2.45, 2.15)
cinema.lens(0.2, 0)
cinema.cut { x = -76, z = 45, distance = 80, pitch = 18, yaw = 16 }
server.time.speed(4)
server.time.resume()
ready(0.18)
server.time.pause()

-- Every squad formed in the shape it asked for, and keeps most of its
-- men: what the battle shows rests on that.
local function check()
   local seen: { [number]: Rank } = {}
   for _, r in ranks do
      local place = assert(server.components.SquadRuntime(r.officer), "an officer leads a squad")
      local squad = place.squad_id
      assert(squad ~= 0 and not seen[squad], "each officer leads a squad of his own")
      seen[squad] = r
      local shape = ""
      for _, f in server.catalog.formations(assert(server.unit(r.officer)).definition) do
         if f.id == place.formation_definition_id then
            shape = f.name
         end
      end
      assert(shape == r.label, "the squad formed as " .. shape .. ", not " .. r.label)
      r.member = {}
      frames(1)
   end
   for side, army in armies do
      stage.verify(army, 2048, side)
      for k, id in army do
         local place = server.components.SquadRuntime(id)
         if place and seen[place.squad_id] then
            table.insert(seen[place.squad_id].member, id)
         end
         if k % 120 == 0 then
            frames(1)
         end
      end
   end
   for i, r in ranks do
      assert(#r.member >= 0.8 * #r.list, "squad " .. i .. " is formed")
   end
end
check()
server.time.resume()
ready(8)
server.time.speed(1)
ready(9)
for _, id in fires do
   server.editing.health(id, 240, 2400)
end
server.diplomacy.set(1, 2, true)
server.diplomacy.set(2, 1, true)
for side = 1, 2 do
   local toward = if side == 1 then 1 else -1
   for i, group in battery[side] do
      go(group, side, ({ -83, -67, -36 })[i], 47 - toward * 6, true)
   end
end
for i, r in ranks do
   if i == 1 or i == 3 or i == 12 or i == 14 or i == 16 or i == 2 or i == 13 or i == 7 then
      local toward = if r.side == 1 then 1 else -1
      go(
         r.member,
         r.side,
         if r.x > -50 then -35 else r.x * 0.73 - 22,
         46 + toward * (if r.kind == "p" then 17 else 9),
         true
      )
   end
end
for _, i in { 8, 9, 10, 11, 19, 20, 21, 22 } do
   local r = ranks[i]
   local a = math.rad(r.angle + (if i % 2 == 0 then -20 else 14))
   local goal = v(if r.x > -50 then -36 else r.x * 0.65 - 29, 0, 46 + (r.z - 46) * 0.57)
   local why = server.submit(r.side, {
      move = {
         unit_ids = r.member,
         to = goal,
         facing = v(math.sin(a), 0, math.cos(a)),
         attack_move = true,
      },
   })
   assert(not why, tostring(why))
end
ready(10.5)
for side = 1, 2 do
   local toward = if side == 1 then 1 else -1
   go(horse[side][1], side, -66, 46 + toward * 13, true)
   go(horse[side][3], side, -37, 44 + toward * 14, true)
   go(horse[side][2], side, -83, 48 - toward * 15, false)
end
ready(13)
for _, index in { 4, 5, 6, 15, 17, 18 } do
   local r = ranks[index]
   go(
      r.member,
      r.side,
      if r.x > -50 then -51 else r.x * 0.68 - 24,
      if r.x > -50 then 58 elseif r.side == 1 then 43 else 53,
      true
   )
end
for side = 1, 2 do
   go(horse[side][2], side, -79, if side == 1 then 54 else 40, true)
end
ready(14.25)
-- Marches a squad to a point, facing the angle, without stopping to fight.
local function advance(i: number, x: number, z: number, angle: number)
   local r = ranks[i]
   local a = math.rad(angle)
   local why = server.submit(r.side, {
      move = {
         unit_ids = r.member,
         to = v(x, 0, z),
         facing = v(math.sin(a), 0, math.cos(a)),
         attack_move = false,
      },
   })
   assert(not why, tostring(why))
end
advance(4, -98, 38, -24)
advance(5, -69, 41, 31)
advance(8, -85, 30, 27)
advance(9, -106, 33, 12)
advance(15, -89, 53, 208)
advance(19, -96, 61, 146)
advance(18, -50, 57, 238)
ready(15)
server.time.pause()
local function lift(t: number)
   local f = ease((t - 0.05) / 0.88)
   local x, z, heading, back = -77.2, 45, 18, 80
   local pitch = 20.3 + 4.4 * f
   client.camera.set {
      x = x - back * math.sin(math.rad(heading)),
      z = z - back * math.cos(math.rad(heading)),
      height = back * math.tan(math.rad(pitch)) + 1.2,
      heading = heading,
      pitch = pitch,
      focal = focal(21.95),
   }
end
lift(0)
frames(12)
server.time.speed(0.85)
local count = scenario.shot { name = "river", seconds = 10 }
-- The rail counts sixty steps a second whatever the video's rate, so the
-- shot frames alike at any rate.
local scale = 600 / count
local first, second = false, false
server.time.resume()
-- A few frames past the shot's length, so its last frame is drawn before the cut.
for i = 0, count + 9 do
   local step = i * scale
   if not first and step >= 115 then
      first = true
      advance(8, -82, 35, 34)
      advance(19, -105, 47, 158)
   end
   if not second and step >= 240 then
      second = true
      advance(5, -68, 48, 25)
      advance(9, -102, 41, 41)
   end
   lift(math.min(1, step / 600))
   frames(1)
end
server.time.pause()
scenario.cut()
return "done"
