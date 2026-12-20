--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Following a player in a replay: a village's peasants are boxed with the
-- mouse and sent to the shore. The match is recorded as played, then its
-- replay watches through that player's eyes, their cursor, their selection
-- box and the order they gave. Record it with -c3-record; played on its own, it films nothing.
local cinema = require "@lib/cinema"
local client = require "@engine/client"
local scenario = require "@engine/scenario"
local server = require "@engine/server"
local stage = require "@lib/stage"

local v = vector.create

-- A focal length that shows field degrees from the top of a 1080-line
-- view to its bottom: the camera is played outside any shot, at the
-- window's size, and the replay that follows it is filmed at the film's.
local function focal(field: number): number
   return 1080 * 25.4 / (768 * math.tan(math.rad(field / 2)))
end

local function on_screen(x: number, z: number): vector
   local at =
      assert(client.camera.screen(v(x, 0, z), server.terrain.height(v(x, 0, z))), "the point shows")
   return cinema.screen(at.x, at.z)
end

scenario.play {
   settings = { Locale = "en", InterfaceScale = "1.22", MusicVolume = "0" },
   map = {
      generator = "classic",
      size = "normal",
      shape = "islands",
      relief = "low-mountains",
      mines = "poor",
      season = "summer",
      seed = "1393753992385309920",
   },
   weather_seed = 155,
   rules = { resources = "millions", cheats = "on", ["start-paused"] = "on" },
   countries = {
      { nation = "eng", team = 1, color = 0, name = "West" },
      { nation = "aus", team = 2, color = 1, name = "East" },
   },
}
server.time.pause()
stage.countries { "eng", "aus" }
stage.clear_armies()
client.screen.part("build", false)
server.diplomacy.set(1, 2, false)
server.diplomacy.set(2, 1, false)

stage.building("engcen", -98, -42, { slot = 1 })
for _, h in { { -90, -35 }, { -105, -37 }, { -112, -48 }, { -76, -36 }, { -86, -31 } } do
   pcall(stage.building, "enghou", h[1], h[2], { slot = 1 })
end
stage.building("auscen", 30, -6, { slot = 2 })
stage.unit("peaaus", 38, -3, { slot = 2 })
local peasants = stage.units("peaeng", 9, -82, -50, { slot = 1, columns = 3, spacing = 1.3 })

-- The player's own camera over the village, as they left it.
local function look(distance: number)
   local heading, pitch = 15, 46
   local yaw, down = math.rad(heading), math.rad(pitch)
   local back = distance * math.cos(down)
   client.camera.set {
      x = -88 - back * math.sin(yaw),
      z = -48 - back * math.cos(yaw),
      height = client.terrain.surface(v(-88, 0, -48)) + distance * math.sin(down),
      heading = heading,
      pitch = pitch,
      focal = focal(42),
   }
end
look(64)
server.time.speed(1)
server.time.resume()
cinema.wait(1)

-- Played: a box over the nine, then a right click on the shore.
cinema.cursor(true)
cinema.glide(on_screen(-78, -62), 0.6)
local middle = assert(stage.centre(peasants), "the peasants stand")
cinema.drag(
   on_screen(middle.x - 7, middle.z + 7),
   on_screen(middle.x + 7, middle.z - 7),
   { seconds = 1.2 }
)
cinema.wait(0.5)
cinema.click(on_screen(-68, -64), { right = true, seconds = 1 })
cinema.wait(4)
cinema.cursor(false)
local picked = client.selection.get()
local started = picked:count()
local standing = #stage.alive(peasants)
assert(started == standing, `the box took {started} of {standing} peasants`)

-- Watched: the replay from the start, through the player's eyes.
assert(scenario.replay(), "the replay opens")
client.screen.part("build", false)
client.replay.pause(true)
client.replay.seek(0.5)
client.replay.watch(1)
-- The whole field, not only what that player had seen of it.
client.replay.fog(false)
client.replay.speed(1)
cinema.wait(0.5)
scenario.shot { name = "follow", seconds = 7, panels = true }
client.replay.pause(false)
cinema.wait(7)
scenario.cut()
