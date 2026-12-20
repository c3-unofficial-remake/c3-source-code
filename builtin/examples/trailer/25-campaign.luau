--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Campaign: the first mission stands chosen, the pointer goes to Load and
-- presses it, and the mission opens on its briefing. Driven through the
-- interface as a player clicks it; the mission plays in this game. Record
-- it with -c3-record; played on its own, it films
-- nothing.
local cinema = require "@lib/cinema"
local client = require "@engine/client"
local scenario = require "@engine/scenario"

assert(
   scenario.menu { settings = { Locale = "en", InterfaceScale = "1.38", PlayerName = "Player" } },
   "the main menu opens"
)
cinema.ok(client.ui.open "campaigns")
local first = "campaigns/files-table/row[Peace]"
cinema.wait_shown(first)
cinema.ok(client.ui.select("campaigns/files-table", "Peace"))
-- The mission's picture and description load before the shot.
cinema.wait(1.5)

cinema.cursor(true)
cinema.glide(cinema.screen(0.45, 0.62), 0)
scenario.shot { name = "campaign-menu", seconds = 352 / 60, panels = true }
cinema.wait(4)
cinema.press_ui("campaigns/load", 1.4)
cinema.wait(352 / 60 - 4 - 1.55)
scenario.cut()
cinema.cursor(false)

assert(scenario.follow(), "the mission starts")
cinema.wait_shown("mission-dialog", 120)
cinema.wait(0.2)
scenario.shot { name = "campaign-briefing", seconds = 474 / 60, panels = true }
cinema.wait(474 / 60)
assert(client.ui.shown "mission-dialog", "the briefing stays open")
scenario.cut()
