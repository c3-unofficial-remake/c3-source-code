--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The game's own interface text and bot player names, by the original's
-- locale folder name, then by key; English holds every key, and the engine
-- reads a key a locale lacks in English. Also the loading screen's hints,
-- the keys of their texts by group.
local texts: { [string]: { [string]: string } }, hints: { [string]: { string } } = ...

local TABLES: { [string]: { { [string]: string } } } = {
   en = { require "@interface/locale/en", require "@interface/locale/botnames/en" },
   uk = { require "@interface/locale/uk", require "@interface/locale/botnames/uk" },
   pl = { require "@interface/locale/pl", require "@interface/locale/botnames/pl" },
   cs = { require "@interface/locale/cs", require "@interface/locale/botnames/cs" },
   de = { require "@interface/locale/de", require "@interface/locale/botnames/de" },
   fr = { require "@interface/locale/fr", require "@interface/locale/botnames/fr" },
   ru = { require "@interface/locale/ru", require "@interface/locale/botnames/ru" },
   tu = { require "@interface/locale/tu", require "@interface/locale/botnames/tu" },
}

for locale, tables in pairs(TABLES) do
   local own = texts[locale] or {}
   for _, entries in ipairs(tables) do
      for key, text in pairs(entries) do
         if own[key] ~= nil then
            error(locale .. " repeats the key " .. key, 0)
         end
         own[key] = text
      end
   end
   texts[locale] = own
end

for group, keys in pairs(require "@interface/hints") do
   hints[group] = keys
end
