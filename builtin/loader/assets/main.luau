--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The asset stage's entry: the data packages build and change the asset
-- data as layers, the base game's first, and C# gets the lot as one packed
-- record. The host takes the table this returns and calls C3.assets on the
-- main coroutine; it answers "load" with a layer's compiled chunk and
-- "files" with the file each asset key names.
local C3 = require "@lib/shared"
local Assets = require "@lib/assets"
local pack = require "@lib/pack"

-- layers: { id, source } of every data package that brings an assets.luau,
-- in order. A layer is run with the data.
function C3.assets(layers: { { id: string, source: string } }, record: string): string
   table.clear(Assets.files)
   local data: C3AssetData = { named = {}, errors = {}, warnings = {} }
   for _, layer in ipairs(layers) do
      local build: (C3AssetData) -> () =
         coroutine.yield("load", layer.id .. "/assets", layer.source)
      build(data)
   end

   -- The file of every asset key a row names, whoever wrote the row.
   return pack(record, data, function(named: { [string]: boolean })
      local keys: { string } = {}
      for key in pairs(Assets.files) do
         named[key] = true
      end
      for key in pairs(named) do
         keys[#keys + 1] = key
      end
      table.sort(keys)
      local files: { C3AssetFileRow } = {}
      local index = 0
      local resolved: string = coroutine.yield("files", table.concat(keys, "\n"))
      for file in string.gmatch(resolved .. "\n", "([^\n]*)\n") do
         index = index + 1
         if file ~= "" then
            files[#files + 1] = { key = keys[index], file = file }
         end
      end
      data.files = files
   end)
end

return C3
