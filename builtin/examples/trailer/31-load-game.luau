--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- From a played match to its video: a short skirmish is played and saved as
-- every match is, Load Game lists it, the pointer presses Watch, and in the
-- replay the spectator menu opens Record, whose start goes to the time
-- shown. Driven through the interface as a player clicks it. Record it with
-- -c3-record; played on its own, it films nothing.
local cinema = require "@lib/cinema"
local client = require "@engine/client"
local scenario = require "@engine/scenario"
local server = require "@engine/server"
local stage = require "@lib/stage"

local v = vector.create

stage.play {
   settings = { Locale = "en", InterfaceScale = "1.26", MusicVolume = "0" },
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
stage.building("engcen", -98, -42, { slot = 1 })
stage.building("auscen", 30, -6, { slot = 2 })
local west = stage.units("musketeer", 30, -84, -52, { slot = 1, columns = 10, facing = 90 })
local east = stage.units("pikeman", 30, -62, -52, { slot = 2, columns = 10, facing = 270 })
server.time.speed(2)
server.time.resume()
local function charge(side: number, ids: { number }, to: vector)
   local refused = server.submit(side, { move = { unit_ids = ids, to = to, attack_move = true } })
   assert(not refused, tostring(refused))
end
charge(1, west, v(-66, 0, -52))
charge(2, east, v(-82, 0, -52))
cinema.wait_until(function()
   return server.match.seconds() >= 40
end, 120, "the skirmish plays out")

-- Load Game, the match just played first in its list.
assert(
   scenario.menu { settings = { Locale = "en", InterfaceScale = "1.26" } },
   "the main menu opens"
)
cinema.ok(client.ui.open "load-game")
cinema.wait_until(function()
   return #client.ui.controls("load-game/files-table", "row") > 0
end, 20, "Load Game lists the match")
local first =
   assert(client.ui.controls("load-game/files-table", "row")[1].name, "the newest match has a name")
cinema.ok(client.ui.select("load-game/files-table", first))
-- Its picture and minimap show where the match left them.
cinema.wait(2)

cinema.cursor(true)
cinema.glide(cinema.screen(0.3, 0.7), 0)
scenario.shot { name = "picker", seconds = 4, panels = true }
cinema.wait(1.2)
cinema.press_ui("load-game/watch", 1.6)
cinema.wait(1.2)
scenario.cut()

assert(scenario.follow(), "the replay opens")
client.replay.pause(true)
client.replay.seek(18)
-- The skirmish in view, as the player turns the camera to it.
client.camera.set {
   x = -76,
   z = -100,
   height = client.terrain.surface(v(-74, 0, -52)) + 46,
   heading = 2,
   pitch = 42,
}
cinema.wait(0.5)
cinema.glide(cinema.screen(0.5, 0.5), 0)
scenario.shot { name = "recorder", seconds = 7, panels = true }
client.replay.pause(false)
cinema.wait(1)
cinema.press_ui("spectator-menu", 0.8)
cinema.wait(0.4)
cinema.press_ui("spectator-menu-record", 0.6)
cinema.wait_shown("recorder", 5)
cinema.wait(0.8)
cinema.press_ui("recorder/recorder-in-current", 1)
cinema.wait(0.6)
cinema.glide(cinema.ui "recorder/recorder-record", 1)
cinema.wait(1)
scenario.cut()
cinema.cursor(false)
