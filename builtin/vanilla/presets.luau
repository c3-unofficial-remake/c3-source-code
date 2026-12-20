--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The values the preset match rules take, in the order the Custom Game
-- lists them, with the original's labels: the ids are what the rules
-- carry. The map generator is server.luau's.
local Enums = require "@lib/enums"
local Kind = Enums.ResourcePresetKind

-- The original's start options in startid order from 0, the rows of
-- startingsettings.cfg (starts.luau); 0 is the generator's peasants.
local START_OPTIONS = {
   { "default", "default" },
   { "army", "armysmall" },
   { "big-army", "armymedium" },
   { "huge-army", "armylarge" },
   { "army-of-peasants", "peasantslot" },
   { "different-nations", "differentnations" },
   { "towers", "towers" },
   { "cannons", "cannons" },
   { "cannons-and-howitzers", "cannonsandhowitzers" },
   { "barracks18", "barrack18" },
   { "barracks17", "barrack17" },
   { "village", "village" },
   { "log-cabins", "logcabins" },
   { "union", "union" },
}

local starts: { C3StartPresetRow } = {}
for index, option in ipairs(START_OPTIONS) do
   starts[index] = {
      id = option[1],
      label = "@randommap.settings.startingunits." .. option[2],
      default = index == 1,
      peasants = index == 1,
   }
end

-- The peace times the original's scripts offer, shortest first.
local function peace_times(offered: { number }): { C3DurationPresetRow }
   local peace: { C3DurationPresetRow } =
      { { id = "none", label = "@randommap.settings.peacetime.default", default = true } }
   for _, minutes in ipairs(offered) do
      peace[#peace + 1] = {
         id = "minutes" .. minutes,
         label = "@randommap.settings.peacetime." .. minutes,
         minutes = minutes,
      }
   end
   return peace
end

-- The game times, labelled as the original's peace times up to 4 hours.
local limits: { C3DurationPresetRow } = {}
for _, minutes in ipairs { 30, 45, 60, 90, 120, 240, 480 } do
   limits[#limits + 1] = {
      id = "minutes" .. minutes,
      default = minutes == 30,
      minutes = minutes,
      label = if minutes == 480
         then "@ui.match.time_limit.480"
         else "@randommap.settings.peacetime." .. minutes,
   }
end

-- The original's population limits cap each player's housing.
local population: { C3PopulationPresetRow } =
   { { id = "default", label = "@randommap.settings.limit.default", default = true } }
for _, units in ipairs { 500, 750, 1000, 1500, 2200, 3000, 5000, 8000 } do
   population[#population + 1] = {
      id = "units" .. units,
      label = "@randommap.settings.limit.custom",
      label_value = tostring(units),
      units = units,
   }
end
population[#population + 1] =
   { id = "no-housing", label = "@randommap.settings.limit.nobuildingcapacity", no_housing = true }

-- The content presets: the original's options that only ban, by their
-- label's key. Guns are the usages the no-cannons option disables, with the
-- cannon and howitzer research and academy research 19; the toughness
-- variant also takes the blacksmith's and academy's protection research.
-- The market is what the scripts flag a market, diplomacy the diplomatic
-- centre, and warships whatever sails but transports and fishing boats.
local CONTENT = {
   balloons = "ui.match.restrictions.preset.balloons",
   cannons = "ui.match.restrictions.preset.cannons",
   cannons_toughness = "ui.match.restrictions.preset.cannons_toughness",
   mortars = "ui.match.restrictions.preset.mortars",
   warships = "ui.match.restrictions.preset.warships",
   market = "ui.match.restrictions.preset.market",
   diplomacy = "ui.match.restrictions.preset.diplomacy",
}
local Usage = Enums.ObjectUsage
local GUNS = {
   [Usage.Mortar] = true,
   [Usage.SuperMortar] = true,
   [Usage.MultiBarrelCannon] = true,
   [Usage.Cannon] = true,
   [Usage.HardWall] = true,
   [Usage.Tower] = true,
}
local CANNON_RESEARCH =
   { "art.cannon.1.1", "art.cannon.2.1", "art.howitzer.1.1", "art.howitzer.2.1", "aca.19" }
local TOUGHNESS_RESEARCH = { "bla.2", "aca.9", "aca.11" }

-- What a nation's member is to the content presets.
export type Member = { alias: string, usage: C3ObjectUsage, water: boolean, market: boolean }

-- The content presets of these members and balloon research ids, each
-- research id without its nation's prefix.
local function content(members: { Member }, balloons: { string }): { C3ContentPresetRow }
   local function objects(match: (Member) -> boolean): { string }
      local list, seen = {}, {}
      for _, member in ipairs(members) do
         if match(member) and not seen[member.alias] then
            seen[member.alias] = true
            list[#list + 1] = member.alias
         end
      end
      return list
   end
   local guns = objects(function(member)
      return GUNS[member.usage] == true
   end)
   local toughness = table.clone(CANNON_RESEARCH)
   for _, id in ipairs(TOUGHNESS_RESEARCH) do
      toughness[#toughness + 1] = id
   end
   return {
      { key = CONTENT.balloons, research = balloons },
      { key = CONTENT.cannons, objects = guns, research = CANNON_RESEARCH },
      { key = CONTENT.cannons_toughness, objects = guns, research = toughness },
      {
         key = CONTENT.mortars,
         objects = objects(function(member)
            return member.usage == Usage.SuperMortar
         end),
      },
      {
         key = CONTENT.warships,
         objects = objects(function(member)
            return member.water and member.usage ~= Usage.Transport and member.usage ~= Usage.Fisher
         end),
      },
      {
         key = CONTENT.market,
         objects = objects(function(member)
            return member.market
         end),
      },
      {
         key = CONTENT.diplomacy,
         objects = objects(function(member)
            return member.usage == Usage.DiplomaticCenter
         end),
      },
   }
end

-- The rule selects whose values may be bans, in the order they claim bans:
-- No cannons claims its mortars before Mortars: Without may. A select's
-- values are in the original's 'additional_options' order, labelled with
-- its ids; the ban values name the content presets they stand for.
local function select(key: string, label: string, values: { { any } }): C3ContentSelectRow
   local rows: { C3ContentSelectValueRow } = {}
   for index, value in ipairs(values) do
      rows[index] = { id = value[1], label = label .. "." .. value[2], bans = value[3] }
   end
   return { key = key, label = label, values = rows }
end
local CONTENT_SELECTS: { C3ContentSelectRow } = {
   select("cannons", "@randommap.settings.cannons", {
      { "default", "default" },
      { "no-cannons-towers-walls", "nocannonstowerswalls", { CONTENT.cannons } },
      { "expensive-cannons", "expensivecannons" },
      { "no-cannons-towers-walls-toughness", "noartynodefupg", { CONTENT.cannons_toughness } },
   }),
   select("mortars", "@randommap.settings.mortars", {
      { "default", "default" },
      { "stronger", "stronger" },
      { "weaker", "weaker" },
      { "without", "without", { CONTENT.mortars } },
   }),
   select(
      "balloon",
      "@randommap.settings.balloon",
      { { "default", "default" }, { "no", "no", { CONTENT.balloons } }, { "with", "with" } }
   ),
   select("market-dip", "@randommap.settings.marketdip", {
      { "default", "default" },
      { "no-dip", "nodip", { CONTENT.diplomacy } },
      { "no-market", "nomarket", { CONTENT.market } },
      { "no-both", "noboth", { CONTENT.market, CONTENT.diplomacy } },
      { "expensive-mercs", "expensivemercs" },
   }),
   select(
      "fleet",
      "@randommap.settings.fleet",
      { { "default", "default" }, { "no-warships", "nowarships", { CONTENT.warships } } }
   ),
}

-- The peasants a start point gets, the generator's (steps.luau) and a
-- map's starting set's alike: 18 in rows of three, 0.75 apart, each nudged
-- by up to half of 0.25 either way.
local START_PEASANTS: C3StartPeasantsRow = { count = 18, spacing = 0.75, jitter = 0.25 }

local presets: C3MatchPresetData = {
   start_options = starts,
   -- The original's start resources 0..3; Random is the Custom Game's last
   -- choice. Their labels are the original's words under keys of our own:
   -- a Workshop mod redefines the original's keys by its own amounts.
   resources = {
      {
         id = "one-thousand",
         label = "@ui.custom_game.resources_normal",
         kind = Kind.Amount,
         amount = 1000,
      },
      {
         id = "four-thousand",
         label = "@ui.custom_game.resources_rich",
         kind = Kind.Amount,
         amount = 4000,
      },
      {
         id = "five-thousand",
         label = "@ui.custom_game.resources_thousands",
         kind = Kind.Amount,
         amount = 5000,
         default = true,
      },
      {
         id = "millions",
         label = "@ui.custom_game.resources_millions",
         kind = Kind.Amount,
         amount = 1000000,
      },
      { id = "random", label = "@text.random", kind = Kind.Random, amount = 0 },
      {
         id = "from-map",
         label = "@ui.custom_game.resources_from_map",
         kind = Kind.FromMap,
         amount = 0,
      },
   },
   peace_times = {},
   time_limits = limits,
   population_limits = population,
   -- The original's game-speed modes 0..2 = 7/10/14 where 10 is real time,
   -- slowest first, and a commented-out fourth of 20. The profile's default
   -- is mode 1; ours is deliberately mode 2, the faster game players pick.
   speeds = {
      { id = "normal", label = "@CFG.VALUE.GAMESPEED.0", speed = 0.7 },
      { id = "fast", label = "@CFG.VALUE.GAMESPEED.1", speed = 1 },
      { id = "very-fast", label = "@CFG.VALUE.GAMESPEED.2", speed = 1.4, default = true },
      { id = "ultra-fast", label = "@ui.match.speed.ultrafast", speed = 2 },
   },
   -- Filled by gameplay.luau, which knows the objects (CONTENT below).
   content = {},
   content_selects = {},
   start_peasants = START_PEASANTS,
}

return {
   presets = presets,
   peace_times = peace_times,
   content = content,
   content_selects = CONTENT_SELECTS,
   start_peasants = START_PEASANTS,
   -- A start option's id by the original's startid; none for one the
   -- Custom Game does not offer.
   start_option = function(startid: number): string?
      local option = START_OPTIONS[startid + 1]
      return option and option[1]
   end,
}
