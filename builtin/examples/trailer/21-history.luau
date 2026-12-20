--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- A winter battle between Scotland and Austria in a snowy basin:
-- highlanders, musketeers and grenadiers close in waves, cuirassiers and
-- dragoons charge, howitzers and mortars fire from behind, while both sides
-- keep studying upgrades at their academies, barracks, forges and town
-- centres. The battle is staged live at a higher game speed, then the shot
-- films a stretch of its replay at normal speed from a fixed camera. Record
-- it with -c3-record; played on its own, it films
-- nothing.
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
server.editing.environment(16.55, 0.34, 0.1, 21, 3)
stage.clear_armies()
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

-- A building that does not fit is left out.
local function building(name: string, x: number, z: number, slot: number)
   if pcall(stage.building, name, x, z, { slot = slot }) then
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

-- A move in parts of at most 160 units, each part a little further
-- along, so a whole army does not pile onto one point.
local function submit(side: number, units: { number }, x: number, z: number)
   local alive = stage.alive(units)
   for i = 1, #alive, 160 do
      local part = table.move(alive, i, math.min(i + 159, #alive), 1, {})
      local refused = server.submit(
         side,
         { move = { unit_ids = part, to = v(x, z + (i - 1) / 160 * 1.25), attack_move = true } }
      )
      assert(not refused, tostring(refused))
   end
end

-- Lifts the camera a little when it comes close, so it never grazes the snow.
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
      height = client.terrain.surface(v(x, z))
         + distance * math.sin(down)
         + math.max(0, 1.1 - distance / 70),
      heading = yaw,
      pitch = pitch,
      focal = focal(field),
   }
end

local red: { number }, blue: { number } = {}, {}
local keep1 = stage.building("scocen", -58, 6, { slot = 1 })
local keep2 = stage.building("auscen", 58, 6, { slot = 2 })
local barracks1 = stage.building("scobar", -59, -13, { slot = 1 })
local barracks2 = stage.building("ausbar", 62, 17, { slot = 2 })
local forge1 = stage.building("scobla", -48, -6, { slot = 1 })
local forge2 = stage.building("ausbla", 65, 6, { slot = 2 })
local academy1a = stage.building("scoaca", -44, 7, { slot = 1 })
local academy1b = stage.building("scoaca", -54, 15, { slot = 1 })
local academy1c = stage.building("scoaca", -50, 23, { slot = 1 })
local academy2a = stage.building("ausaca", 66, 25, { slot = 2 })
local academy2b = stage.building("ausaca", 76, 17, { slot = 2 })
local academy2c = stage.building("ausaca", 80, 9, { slot = 2 })

-- Soldiers stand and hold their fire until both sides are in place.
local function wave(
   side: number,
   name: string,
   count: number,
   x: number,
   z: number,
   columns: number,
   facing: number
)
   local ids = stage.units(
      name,
      count,
      x,
      z,
      { slot = side, columns = columns, spacing = 1.04, facing = facing }
   )
   local army = if side == 1 then red else blue
   table.move(ids, 1, #ids, #army + 1, army)
   stage.hold_fire(ids)
   return ids
end

-- Each side's buildings that study, by kind: its academies, barracks,
-- forges and town centres.
local labs: { { [string]: { number } } } = {
   {
      aca = { academy1a, academy1b, academy1c },
      bar = { barracks1, stage.building("scobar", -73, -28, { slot = 1 }) },
      bla = { forge1 },
      cen = { keep1 },
   },
   {
      aca = { academy2a, academy2b, academy2c },
      bar = { barracks2, stage.building("ausbar", 78, 29, { slot = 2 }) },
      bla = { forge2 },
      cen = { keep2 },
   },
}
local choices: { { [string]: { string } } } = { {}, {} }
for side, nation in { "sco", "aus" } do
   for kind in labs[side] do
      local list = {}
      local prefix = nation .. "/" .. nation .. kind .. "."
      for _, row in server.catalog.research(nation) do
         if string.sub(row.name, 1, #prefix) == prefix then
            table.insert(list, row.name)
         end
      end
      choices[side][kind] = list
   end
end

-- Starts a study the side can afford at an idle building of the kind,
-- each study once; false when none would start.
local seen: { [string]: boolean } = {}
local function study(side: number, kind: string): boolean
   local host: number? = nil
   for _, id in labs[side][kind] do
      local state = server.components.ResearchHostState(id)
      if server.exists(id) and (not state or state.research.value == 0) then
         host = id
         break
      end
   end
   if not host then
      return false
   end
   local attempts = 0
   for _, name in choices[side][kind] do
      if seen[name] then
         continue
      end
      seen[name] = true
      if server.submit(side, { research = { host_id = host, research = name } }) then
         continue
      end
      frames(3)
      local state = server.components.ResearchHostState(host)
      if state and state.research.value ~= 0 then
         return true
      end
      attempts += 1
      if attempts == 4 then
         return false
      end
   end
   return false
end

-- Runs the match to game seconds t, starting a study every few seconds,
-- the sides taking turns.
local cycle = { "aca", "bar", "bla", "cen", "aca", "bar", "aca", "bla" }
local nextStudy = 1
local function run_until(t: number)
   while server.match.seconds() < t do
      if nextStudy <= 34 and server.match.seconds() >= 1 + 2.32 * (nextStudy - 1) then
         local side = 1 + (nextStudy - 1) % 2
         local first = math.floor((nextStudy - 1) / 2)
         for j = 0, 3 do
            if study(side, cycle[(first + j) % #cycle + 1]) then
               break
            end
         end
         nextStudy += 1
      else
         frames(1)
      end
   end
end

-- A wave that joins at game seconds t.
local function join(
   t: number,
   side: number,
   name: string,
   count: number,
   x: number,
   z: number,
   columns: number,
   facing: number
): { number }
   run_until(t)
   server.time.pause()
   local ids = wave(side, name, count, x, z, columns, facing)
   server.time.resume()
   return ids
end

wave(1, "highlander", 48, -24, -10, 12, 74)
wave(2, "musketeeraus", 64, 21, 6, 16, 260)
cinema.start()
camera(-3, 1, 69, 20, 24, 24)
server.time.speed(6)
server.time.resume()
run_until(2)
join(6, 1, "highlander", 106, -23, 14, 18, 102)
run_until(8)
join(12, 2, "musketeeraus", 170, 24, -15, 21, 268)
join(17, 1, "grenadier", 132, -15, -24, 18, 58)
run_until(18)
join(23, 1, "highlander", 151, -34, 1, 20, 90)
run_until(25)
join(27, 2, "grenadier", 114, 34, 2, 18, 250)
local riders1 = join(31, 1, "cuirassier", 74, -25, -43, 12, 33)
local riders2 = join(36, 2, "dragoon18", 136, 38, 38, 15, 230)
join(40, 1, "howitzer", 7, -32, -16, 7, 68)
join(40, 2, "mortar", 8, 35, 13, 8, 224)
run_until(44)
server.time.pause()
server.diplomacy.set(1, 2, true)
server.diplomacy.set(2, 1, true)
stage.open_fire(stage.all(red, blue))
submit(1, red, 12, 0)
submit(2, blue, -12, 1)
server.time.resume()
run_until(59)
submit(1, riders1, 18, 8)
submit(2, riders2, -20, 1)
run_until(75)
submit(1, red, 20, 0)
submit(2, blue, -20, 0)
run_until(99)
server.time.pause()

-- The map editor keeps its own world and has no replay, so there the
-- battle plays on live instead.
local replaying = scenario.replay()
local replay = client.replay
if replaying then
   replay.pause(true)
   replay.watch(0)
   replay.fog(false)
end
cinema.start()
-- The volleys hang in heavy smoke that lingers and spreads wide.
client.screen.smoke(2.1, 1.75)
client.screen.interface(false)
client.screen.markers(false)
if replaying then
   replay.seek(61.75)
   replay.speed(1)
end
camera(-1, 1, 70, 21, 27, 24)
frames(12)
local count = scenario.shot { name = "battle", seconds = 4.9 }
camera(-1, 1, 70, 21, 27, 24)
if replaying then
   replay.pause(false)
else
   server.time.speed(1)
   server.time.resume()
end
-- A few frames past the shot's length, so its last frame is drawn before the cut.
frames(count + 12)
if replaying then
   replay.pause(true)
else
   server.time.pause()
end
scenario.cut()
return "done"
