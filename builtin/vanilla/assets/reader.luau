--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The reader of the original's section files for one run of the asset
-- stage: the host answers "resolve" with the file a section file's path
-- names, in the asset overrides or the game, and "text" with its text. A
-- file is parsed once.
local S = require "@original/sections"

local files: { [string]: S.SectionFile } = {}
return S.reader(function(path: string): S.SectionFile
   local known = files[path]
   if known then
      return known
   end
   local resolved: string? = coroutine.yield("resolve", path)
   if not resolved then
      error("Cossacks asset was not found: " .. path, 0)
   end
   local read = S.parse(path, coroutine.yield("text", resolved))
   files[path] = read
   return read
end)
