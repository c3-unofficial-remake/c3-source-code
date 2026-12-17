--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Generated sizes past the original's Huge: 8, 16 and 32 times Normal's
-- area, rounded down to whole 64-cell terrain chunks. They are values
-- of the game's size field, whose number is the cells a side; the
-- generator's Tiny-only rules stay Tiny's.
local gen = require "@engine/gen"

gen.value("size", { id = "larger-maps/giant", label = "@larger-maps.size.giant", value = 896 })
gen.value(
   "size",
   { id = "larger-maps/colossal", label = "@larger-maps.size.colossal", value = 1280 }
)
gen.value("size", { id = "larger-maps/titanic", label = "@larger-maps.size.titanic", value = 1792 })
