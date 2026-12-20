--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The achievements, after the interface text's layer: the catalog in the
-- order the Achievements window lists them, and each one's name and
-- description by locale.
local catalog = require "@achievements/achievements"
local texts: { [string]: { [string]: string } }, _, achievements: { catalog.Achievement } = ...

local TABLES: { [string]: { [string]: string } } = {
   en = require "@achievements/locale/en",
   uk = require "@achievements/locale/uk",
   pl = require "@achievements/locale/pl",
   cs = require "@achievements/locale/cs",
   de = require "@achievements/locale/de",
   fr = require "@achievements/locale/fr",
   ru = require "@achievements/locale/ru",
   tu = require "@achievements/locale/tu",
}

for locale, entries in pairs(TABLES) do
   local own = texts[locale] or {}
   for key, text in pairs(entries) do
      if own[key] ~= nil then
         error(locale .. " repeats the key " .. key, 0)
      end
      own[key] = text
   end
   texts[locale] = own
end

for _, entry in ipairs(catalog) do
   table.insert(achievements, entry)
end
