--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Larger Maps' Titanic size: four English towns on a map of 1792 by 1792
-- metres. A column of pikemen and musketeers marches out of the first town
-- while the camera pulls back and up until the minimap's whole map shows
-- how little of it the view covers. Record it with -c3-record; played on its own, it films nothing.
local cinema = require "@lib/cinema"
local client = require "@engine/client"
local scenario = require "@engine/scenario"
local server = require "@engine/server"
local stage = require "@lib/stage"

local function v(x: number, z: number): vector
   return vector.create(x, 0, z)
end

local home = stage.play {
   settings = {
      Locale = "en",
      InterfaceScale = "1.53",
      ShowWeaponRanges = "false",
      NewUI = "true",
      Addons = "larger-maps=1",
   },
   map = {
      generator = "classic",
      size = "larger-maps/titanic",
      shape = "land",
      season = "summer",
      relief = "low-mountains",
      seed = "324508639",
   },
   rules = {
      resources = "five-thousand",
      cheats = "on",
      balloon = "with",
      ["start-paused"] = "on",
      ["addon.larger-maps"] = "on",
   },
   countries = {
      { nation = "eng", team = 1, color = 0 },
      { nation = "eng", team = 2, color = 1 },
      { nation = "eng", team = 3, color = 2 },
      { nation = "eng", team = 4, color = 3 },
   },
}

server.time.pause()
client.screen.fog(false)
client.screen.part("build", false)
client.screen.part("scores", false)
client.screen.part("messages", false)

-- Every town the same: a clearing, houses, a barracks, a mill, two
-- towers and groves around it, its army drawn up in front.
local columns: { { number } } = {}
for slot = 1, 4 do
   local at = assert(stage.start(slot), "every country has a start")
   -- The clearing a few objects a frame: a Titanic map's woods are dense.
   for index, id in server.editing.near(at, 26) do
      if server.exists(id) then
         server.editing.remove(id)
      end
      if index % 10 == 0 then
         client.time.frame()
      end
   end
   local buildings: { { name: string, x: number, z: number } } = {
      { name = "enghou", x = -12, z = 10 },
      { name = "enghou", x = 12, z = 10 },
      { name = "enghou", x = -16, z = -6 },
      { name = "engbar", x = 14, z = -10 },
      { name = "eurmil", x = -2, z = 18 },
      { name = "eurtow", x = 22, z = 18 },
      { name = "eurtow", x = -22, z = -18 },
   }
   for _, b in buildings do
      pcall(stage.building, b.name, at.x + b.x, at.z + b.z, { slot = slot })
      client.time.frame()
   end
   for index = 1, 30 do
      local angle = index * 2.399
      local distance = 30 + (index % 7) * 2.5
      pcall(
         stage.scenery,
         "pine1",
         at.x + math.cos(angle) * distance,
         at.z + math.sin(angle) * distance
      )
      client.time.frame()
   end
   local pikes =
      stage.units("pikeman", 72, at.x + 8, at.z - 26, { slot = slot, columns = 12, spacing = 1.1 })
   client.time.frame()
   local muskets = stage.units(
      "musketeer",
      78,
      at.x - 8,
      at.z - 26,
      { slot = slot, columns = 13, spacing = 1.1 }
   )
   columns[slot] = stage.all(pikes, muskets)
   client.time.frame()
end

-- The first town raises a host: block after block drawn up ahead of its
-- column, more than a thousand men, so the pulled-back view still reads
-- as an army on the march across a map that dwarfs it.
local march = v(home.x * 0.55, home.z * 0.55)
local away = vector.normalize(v(home.x, home.z) - march)
local across = v(-away.z, away.x)
for row = 1, 4 do
   for side = -1, 1, 2 do
      local at = home - away * (40 + 14 * row) + across * (side * 16)
      local troop = if (row + side) % 2 == 0 then "pikeman" else "musketeer"
      local ids = stage.units(troop, 150, at.x, at.z, { slot = 1, columns = 15, spacing = 1.1 })
      table.move(ids, 1, #ids, #columns[1] + 1, columns[1])
      client.time.frame()
   end
end
for i = 1, #columns[1], 150 do
   local part = table.move(columns[1], i, math.min(i + 149, #columns[1]), 1, {})
   local refused =
      server.submit(1, { move = { unit_ids = part, to = march + across * ((i % 600) / 30 - 10) } })
   assert(not refused, tostring(refused))
   if i % 600 == 1 then
      client.time.frame()
   end
end
server.time.speed(1)
server.time.resume()

-- From close over the column to high above the town: the pitch steepens,
-- the camera backs away and the focal length shortens as it climbs.
local function pose(t: number)
   local centre = stage.centre(columns[1]) or home
   local pitch = 39 + (57 - 39) * t
   local distance = 147 + (381 - 147) * t
   local heading = 32
   local down, around = math.rad(pitch), math.rad(heading)
   local eye = distance * math.cos(down)
   client.camera.set {
      x = centre.x - eye * math.sin(around),
      z = centre.z - eye * math.cos(around),
      height = client.terrain.surface(centre) + distance * math.sin(down),
      heading = heading,
      pitch = pitch,
      focal = 224 + (108 - 224) * t,
      depth = math.max(650, distance * 2.2),
   }
end

pose(0)
cinema.wait(1.5)
scenario.shot { name = "titanic", seconds = 7, panels = true }
cinema.tween(7, "smooth", pose)
scenario.cut()
