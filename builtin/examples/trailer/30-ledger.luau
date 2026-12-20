--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The match's ledger: four countries in two teams raise armies and clash;
-- then the replay opens Statistics through the game menu, and the pointer
-- goes through its Scoreboard, Army, Resources, Resource graph and Overview
-- tabs. The armies are staged and ordered by the script. Record it with
-- -c3-record; played on its own, it films nothing.
local cinema = require "@lib/cinema"
local client = require "@engine/client"
local scenario = require "@engine/scenario"
local server = require "@engine/server"
local stage = require "@lib/stage"

local v = vector.create

stage.play {
   settings = { Locale = "en", InterfaceScale = "1.28", MusicVolume = "0" },
   map = {
      generator = "classic",
      size = "normal",
      shape = "land",
      season = "summer",
      relief = "perfect-plain",
      mines = "rich",
      seed = "5531",
   },
   weather_seed = 77,
   rules = { resources = "millions", cheats = "on", ["start-paused"] = "on" },
   countries = {
      { nation = "sco", team = 1, color = 0, name = "Highlands" },
      { nation = "aus", team = 2, color = 1, name = "Danube" },
      { nation = "eng", team = 1, color = 2, name = "Channel" },
      { nation = "pol", team = 2, color = 3, name = "Vistula" },
   },
}
server.time.pause()
stage.countries { "sco", "aus", "eng", "pol" }
stage.clear_armies()

-- Each country's army a little further from the middle, the teams on
-- either side of it; they meet in waves.
local armies: { { number } } = {}
local layout: { { troop: string, x: number, z: number, facing: number } } = {
   { troop = "highlander", x = -40, z = -12, facing = 90 },
   { troop = "musketeer", x = 40, z = -12, facing = 270 },
   { troop = "musketeer", x = -52, z = 14, facing = 90 },
   { troop = "pikeman", x = 52, z = 14, facing = 270 },
}
-- A town for each, behind its army, keeps every country in the match.
local towns: { { name: string, x: number, z: number } } = {
   { name = "scocen", x = -80, z = -14 },
   { name = "auscen", x = 80, z = -14 },
   { name = "engcen", x = -88, z = 22 },
   { name = "polcen", x = 88, z = 22 },
}
for slot, town in towns do
   stage.building(town.name, town.x, town.z, { slot = slot })
   client.time.frame()
end
for slot, row in layout do
   armies[slot] = stage.units(
      row.troop,
      90,
      row.x,
      row.z,
      { slot = slot, columns = 15, spacing = 1.05, facing = row.facing }
   )
   client.time.frame()
end

server.time.speed(4)
server.time.resume()
cinema.wait_until(function()
   return server.match.seconds() >= 20
end, 60, "the armies settle")
local battle = server.match.seconds() + 6
for slot, ids in armies do
   local towards = if slot % 2 == 1 then 6 else -6
   local refused =
      server.submit(slot, { move = { unit_ids = ids, to = v(towards, 0, 0), attack_move = true } })
   assert(not refused, tostring(refused))
end
cinema.wait_until(function()
   return server.match.seconds() >= battle + 90
end, 180, "the battle plays out")

assert(scenario.replay(), "the replay opens")
client.replay.pause(true)
client.replay.seek(client.replay.state().length - 1)
cinema.ok(client.ui.open "statistics")
cinema.wait(1)

cinema.cursor(true)
cinema.glide(cinema.screen(0.5, 0.55), 0)
scenario.shot { name = "chart", seconds = 14, panels = true }
cinema.wait(2)
for _, tab in
   { "tab-scoreboard", "tab-army", "tab-resources", "tab-resource-graph", "tab-overview" }
do
   cinema.press_ui("match-statistics/" .. tab, 0.8)
   cinema.wait(1.6)
end
scenario.cut()
cinema.cursor(false)
assert(client.ui.escape(), "Escape closes Statistics")
cinema.wait(0.3)
if client.ui.shown "in-game-menu/panel" then
   client.ui.escape()
end
