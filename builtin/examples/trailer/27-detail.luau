--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The details a player meets: a tower's range, then a tower and a
-- howitzer's together; a galley's and a frigate's on the water; photo mode
-- with its markers and interface off; and the Achievements list scrolling.
-- Each is the player's own control: a selection, photo mode's checkboxes
-- and sliders, the main menu. Record it with -c3-record;
-- played on its own, it films nothing.
local cinema = require "@lib/cinema"
local client = require "@engine/client"
local scenario = require "@engine/scenario"
local server = require "@engine/server"
local stage = require "@lib/stage"

local v = vector.create

local function focal(field: number): number
   return client.camera.get().rows * 25.4 / (768 * math.tan(math.rad(field / 2)))
end

local function aim(
   x: number,
   z: number,
   distance: number,
   pitch: number,
   heading: number,
   field: number
)
   local yaw, down = math.rad(heading), math.rad(pitch)
   local back = distance * math.cos(down)
   client.camera.set {
      x = x - back * math.sin(yaw),
      z = z - back * math.cos(yaw),
      height = client.terrain.surface(v(x, 0, z)) + distance * math.sin(down),
      heading = heading,
      pitch = pitch,
      focal = focal(field),
   }
end

local function select(ids: { number })
   client.selection.set(client.sets.query { ids = ids })
end

scenario.play {
   settings = {
      Locale = "en",
      InterfaceScale = "1.24",
      ShowWeaponRanges = "true",
      MusicVolume = "0",
   },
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
   rules = {
      resources = "millions",
      cheats = "on",
      ["start-paused"] = "on",
      ["addon.fleet"] = "on",
   },
   countries = {
      { nation = "aus", team = 1, color = 0, name = "Vienna" },
      { nation = "tur", team = 2, color = 1, name = "Edirne" },
   },
}
server.time.pause()
stage.countries { "aus", "tur" }
stage.clear_armies()
client.screen.fog(false)
client.screen.part("build", false)
client.screen.part("messages", false)
server.diplomacy.set(1, 2, false)
server.diplomacy.set(2, 1, false)

stage.building("auscen", -91, -50, { slot = 1 })
stage.building("turcen", 30, -6, { slot = 2 })
-- A peasant keeps the second country in the match.
stage.unit("peatur", 35, -11, { slot = 2 })
local tower = stage.building("eurtow", -72, -40, { slot = 1 })
local howitzer = stage.unit("howitzer", -66, -50, { slot = 1, facing = 60 })
local galley = stage.unit("galley", -22, -72, { slot = 1, facing = 25 })
local frigate = stage.unit("frigate", -24, -59, { slot = 1, facing = 25 })
for _, h in { { -103, -44 }, { -98, -58 }, { -84, -60 } } do
   pcall(stage.building, "aushou", h[1], h[2], { slot = 1 })
end
server.time.speed(1)
server.time.resume()
cinema.wait(1)

-- A tower's range, then the howitzer's joins it.
aim(-70, -45, 58, 44, 20, 38)
select { tower }
cinema.wait(0.5)
scenario.shot { name = "detail-ranges-land", seconds = 6, panels = true }
cinema.wait(2.5)
select { tower, howitzer }
cinema.wait(3.5)
scenario.cut()

-- The same for a galley and a frigate.
aim(-23, -66, 62, 44, 25, 38)
select { galley }
cinema.wait(0.5)
scenario.shot { name = "detail-ranges-fleet", seconds = 6, panels = true }
cinema.wait(2.5)
select { galley, frigate }
cinema.wait(3.5)
scenario.cut()

-- Photo mode: markers and the interface off by its own checkboxes, then
-- its heading and height sliders turn and lift the camera.
aim(-88, -48, 60, 34, 30, 40)
client.photo.open()
cinema.wait(0.3)
cinema.ok(client.ui.check("photo-markers", false))
cinema.ok(client.ui.check("photo-interface", false))
local heading = assert(client.ui.state "photo-heading").number or 30
local height = assert(client.ui.state "photo-height").number or 40
scenario.shot { name = "detail-photo-mode", seconds = 6, panels = true }
cinema.tween(6, "smooth", function(t)
   client.ui.slide("photo-heading", heading + 40 * t)
   client.ui.slide("photo-height", height + 18 * t)
end)
scenario.cut()
client.photo.close()

-- The Achievements list, scrolled from its top to its end.
assert(
   scenario.menu { settings = { Locale = "en", InterfaceScale = "1.24" } },
   "the main menu opens"
)
cinema.ok(client.ui.open "achievements")
local list = "achievements-table/.unity-scroll-view"
cinema.ok(client.ui.scroll(list, 0))
cinema.wait(0.5)
scenario.shot { name = "detail-achievements", seconds = 5, panels = true }
cinema.wait(0.5)
cinema.tween(4, "smooth", function(t)
   client.ui.scroll(list, t)
end)
cinema.wait(0.5)
scenario.cut()
-- Closed again, as the player leaves it: the next film starts clear.
assert(client.ui.escape(), "Escape closes Achievements")
