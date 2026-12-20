--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Custom Game with Larger Maps on: the pointer opens the map size list,
-- runs down it and picks Titanic, then the preview draws the giant map.
-- Driven through the interface as a player clicks it. Record it with
-- -c3-record; played on its own, it films nothing.
local cinema = require "@lib/cinema"
local client = require "@engine/client"
local scenario = require "@engine/scenario"

assert(
   scenario.menu {
      settings = {
         Locale = "en",
         NewUI = "true",
         InterfaceScale = "1.38",
         Addons = "larger-maps=1",
         PlayerName = "West",
      },
   },
   "the main menu opens"
)
cinema.ok(client.ui.open "custom-game")

local size = ".c3-custom-game/size"
cinema.wait_shown(size)
local state = client.ui.state(size)
assert(
   state and state.choices and table.find(state.choices, "larger-maps/titanic"),
   "Larger Maps offers Titanic"
)
if state.value ~= "normal" then
   cinema.ok(client.ui.select(size, "normal"))
end
cinema.ok(client.ui.scroll(size, nil))
-- The preview of the normal map draws before the shot.
cinema.wait(2)

cinema.cursor(true)
local frames = scenario.shot { name = "choose", seconds = 6, panels = true }
local started = client.time.now()
cinema.glide(cinema.screen(0.75, 0.75), 0)
cinema.wait(0.25)
cinema.pick_ui(size, "larger-maps/titanic", 2)
assert((client.ui.state(size) or {} :: any).value == "larger-maps/titanic", "Titanic is picked")
cinema.wait(math.max(0, 6 - (client.time.now() - started)))
scenario.cut()
assert(frames > 0)

-- The pointer rests aside; the shot starts once the giant map's preview has drawn.
cinema.glide(cinema.screen(0.93, 0.9), 0.5)
cinema.wait_until(function()
   return not client.ui.shown ".c3-custom-game/generation-status"
      or (client.ui.text ".c3-custom-game/generation-status" or "") == ""
end, 120, "the Titanic preview")
scenario.shot { name = "selected", seconds = 4, panels = true }
cinema.wait(4)
scenario.cut()
cinema.cursor(false)
