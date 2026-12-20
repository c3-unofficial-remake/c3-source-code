--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- A short film to try the recorder: musketeers and pikemen meet on a small
-- map of their own, in two shots. Record it with
--   C3 -c3-record <folder> -c3-scenario film-skirmish; played on its own, it films nothing.
local cinema = require "@lib/cinema"
local orders = require "@lib/orders"
local scenario = require "@engine/scenario"
local stage = require "@lib/stage"

local start = stage.play({
   -- The second shot shows the HUD, in the film's language.
   settings = { Locale = "en" },
   map = { generator = "classic", size = "tiny", shape = "land", relief = "plain" },
   rules = { resources = "millions" },
   countries = { { nation = "eng" }, { nation = "tur" } },
}, vector.zero)
local musketeers =
   stage.units("musketeer", 12, start.x - 14, start.z, { columns = 4, spacing = 2, facing = 90 })
local pikemen = stage.units(
   "pikeman",
   12,
   start.x + 14,
   start.z,
   { columns = 4, spacing = 2, facing = -90, slot = 2 }
)

cinema.start()
cinema.cut { x = start.x - 14, z = start.z, distance = 90, pitch = 40, yaw = 30 }

-- The musketeers march, the camera beside them.
scenario.shot { name = "advance", seconds = 2 }
assert(
   orders.move(musketeers, start + vector.create(4, 0, 0), { attack = true }) == nil,
   "the musketeers advance"
)
cinema.fly_to(start, 70, 35, 50, 2)
cinema.wait(0.5)
scenario.cut()

-- The lines meet, seen from the other side.
scenario.shot { name = "clash", seconds = 2, panels = true }
assert(
   orders.move(pikemen, start - vector.create(4, 0, 0), { attack = true }) == nil,
   "the pikemen charge"
)
cinema.cut { x = start.x, z = start.z, distance = 60, pitch = 45, yaw = 200 }
cinema.wait(2.5)
scenario.cut()

cinema.release()
return "done"
