--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Addons: the list of what the game can load, and the pointer turning the
-- fleet addon on. The window is cancelled after the shot, so the player's
-- own addons stay as they were. Driven through the interface as a player
-- clicks it. Record it with -c3-record; played on its
-- own, it films nothing.
local cinema = require "@lib/cinema"
local client = require "@engine/client"
local scenario = require "@engine/scenario"

assert(
   scenario.menu { settings = { Locale = "en", InterfaceScale = "1.24", Addons = "fleet=0" } },
   "the main menu opens"
)
cinema.ok(client.ui.open "addons")
local fleet = "addons/addon-fleet-toggle"
cinema.wait_shown(fleet)
cinema.ok(client.ui.scroll(fleet, nil))
local state = assert(client.ui.state(fleet), "the fleet addon is listed")
assert(state.checked == false, "the fleet addon starts off")
cinema.wait(0.5)

cinema.cursor(true)
cinema.glide(cinema.screen(0.35, 0.8), 0)
scenario.shot { name = "addons", seconds = 7, panels = true }
cinema.wait(1)
cinema.glide(cinema.ui(fleet), 1.3)
cinema.wait(0.3)
cinema.ok(client.ui.check(fleet, true))
cinema.wait(4.5)
scenario.cut()
cinema.cursor(false)
cinema.ok(client.ui.press "addons/addons-cancel")
