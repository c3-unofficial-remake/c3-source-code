--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- A short scenario to try the scenario player: run it from the map
-- editor's Scenarios menu, or drop this file on the game. It fades in,
-- sends a few musketeers on their way while the camera flies along,
-- saves a screenshot and fades out, in under a minute, on a small map
-- of its own (from the map editor, on the editor's world).
local client = require "@engine/client"
local cinema = require "@lib/cinema"
local orders = require "@lib/orders"
local stage = require "@lib/stage"

print "scenario-smoke: staging"
local start = stage.play({
   map = { generator = "classic", size = "tiny", shape = "land", relief = "plain" },
   rules = { resources = "millions" },
   countries = { { nation = "eng" }, { nation = "tur" } },
}, vector.zero)
local troops = stage.units("musketeer", 9, start.x + 8, start.z, { columns = 3, spacing = 2 })

cinema.fade(1, 0)
cinema.start()
cinema.cut { x = start.x + 8, z = start.z, distance = 120, pitch = 40, yaw = 20 }
cinema.fade(0, 1)

local goal = start + vector.create(24, 0, 0)
assert(orders.move(troops, goal) == nil, "the musketeers march")
cinema.fly_to(goal, 80, 35, 60, 6)
cinema.wait(2)
print("scenario-smoke: screenshot " .. tostring(client.capture "scenario-smoke"))
cinema.fade(1, 1)
cinema.release()
print "scenario-smoke: done"
return "done"
