--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The text stage's entry: the game's own interface text, by locale and
-- key, built by the data packages as layers, the base game's first. It
-- reads nothing of the game, so the menus have their text before an
-- install is chosen. The host takes the table this returns and calls
-- C3.texts on the main coroutine; it answers "load" with a layer's
-- compiled chunk.
local C3 = require "@lib/shared"

type Achievement = { id: string, rule: string, target: number }

-- layers: { id, source } of every data package that brings a texts.luau,
-- in order. A layer is run with the texts, the loading screen's hints
-- (the keys of their texts, by group) and the achievements, in the order
-- the Achievements window lists them, and changes them in place.
function C3.texts(
   layers: { { id: string, source: string } }
): ({ [string]: { [string]: string } }, { [string]: { string } }, { Achievement })
   local texts: { [string]: { [string]: string } } = {}
   local hints: { [string]: { string } } = {}
   local achievements: { Achievement } = {}
   for _, layer in ipairs(layers) do
      local build: ({ [string]: { [string]: string } }, { [string]: { string } }, { Achievement }) -> () =
         coroutine.yield("load", layer.id .. "/texts", layer.source)
      local ok, message: any = pcall(build, texts, hints, achievements)
      if not ok then
         error(layer.id .. ": " .. tostring(message), 0)
      end
   end
   return texts, hints, achievements
end

return C3
