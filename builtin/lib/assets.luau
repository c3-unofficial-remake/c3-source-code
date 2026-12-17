--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Asset keys: a row names a file by its path as the game's files spell it,
-- and the asset stage resolves every key a row was given.
local M = {}

-- Every asset key a row names, for the stage to resolve.
M.files = {} :: { [string]: boolean }

-- An asset path as files spell it: quotes, backslashes and a leading ./ go.
function M.normalize(raw: string): string
   local path = string.match(raw, "^%s*(.-)%s*$") :: string
   local first = string.sub(path, 1, 1)
   if #path >= 2 and (first == '"' or first == "'") and string.sub(path, -1) == first then
      path = string.sub(path, 2, -2)
   end
   path = (string.gsub(path, "\\", "/"))
   while string.sub(path, 1, 2) == "./" do
      path = string.sub(path, 3)
   end
   if path == "" then
      error("Section asset path is empty", 0)
   end
   return path
end

-- The key C# looks an asset's file up by; nil for a blank path.
function M.asset(path: string?): string?
   if path == nil or string.find(path, "^%s*$") then
      return nil
   end
   local key = M.normalize(path)
   M.files[key] = true
   return key
end

return M
