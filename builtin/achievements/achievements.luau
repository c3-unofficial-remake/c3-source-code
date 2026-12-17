--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The achievements, in the order the Achievements window lists them. An
-- entry names the rule that counts toward it (C3AchievementTracker) and
-- the count that unlocks it; the rest are the rule's own settings. Its
-- texts are ui.achievement.<id> and ui.achievement.<id>.description.
--
-- What each rule counts, for the local player of a match without cheats:
-- wins, multiplayer_wins, water_wins, wins_with_ai_ally, losses and
-- long_wins count decided matches outside missions that an AI fought on
-- the other side; wins_against_impossible a win alone against `count`
-- bots of `bots` on one team; missions the listed missions won at
-- `difficulty` or above; the statistics rules (research, gathered, sold,
-- population, built, upgrade, unit_upgrades) the best one match outside
-- missions reached, within `minutes` of its start where given and never
-- with `except_resources`. An upgrade is a research of one of `effects`,
-- on one of `units` where listed, whose id ends in `level` or more;
-- unit_upgrades needs both damage and protection there. centre_nations
-- counts, outside missions, the nations of the town centres held at
-- once. What the server reports as it happens counts at once, in
-- missions too: squads_formed, squads_refilled, buildings_burnt (an enemy
-- building burnt out, for whoever last hit it, or brought down by a fire
-- arrow), and mission_tags, a mission's trigger naming one of `tags`,
-- alone or with a deed's mark after a bar, whose distinct marks then
-- count.

export type Achievement = {
   id: string,
   rule: string,
   target: number,
   count: number?,
   minutes: number?,
   amount: number?,
   difficulty: number?,
   bots: { string }?,
   shapes: { string }?,
   missions: { string }?,
   researches: { string }?,
   objects: { string }?,
   suffixes: { string }?,
   usages: { string }?,
   except_resources: { string }?,
   effects: { string }?,
   units: { string }?,
   level: number?,
   tags: { string }?,
}

-- The starting resources the economy achievements never count with.
local RICH = { "millions" }
-- The original's water maps: Peninsulas, Islands and Several Continents.
local WATER = { "peninsulas", "islands", "continents" }
local IMPOSSIBLE = { "hetman/impossible" }

local function campaign(prefix: string): { string }
   local missions = {}
   for index = 1, 5 do
      table.insert(missions, `{prefix}mis{index}`)
   end
   return missions
end

-- Every academy and blacksmith upgrade the original counts toward its
-- all-upgrades achievement: academy 21 and 26 are left out.
local function all_upgrades(): { string }
   local researches = {}
   for index = 1, 36 do
      if index ~= 21 and index ~= 26 then
         table.insert(researches, `aca.{index}`)
      end
   end
   for index = 1, 6 do
      table.insert(researches, `bla.{index}`)
   end
   return researches
end

local ACHIEVEMENTS: { Achievement } = {
   { id = "win_1", rule = "wins", target = 1 },
   { id = "win_10", rule = "wins", target = 10 },
   { id = "win_100", rule = "wins", target = 100 },
   { id = "multiplayer_win_1", rule = "multiplayer_wins", target = 1 },
   { id = "multiplayer_win_10", rule = "multiplayer_wins", target = 10 },
   { id = "multiplayer_win_100", rule = "multiplayer_wins", target = 100 },
   {
      id = "campaign_austria",
      rule = "missions",
      target = 5,
      missions = campaign "aus",
      difficulty = 0,
   },
   {
      id = "campaign_england",
      rule = "missions",
      target = 5,
      missions = campaign "eng",
      difficulty = 0,
   },
   {
      id = "campaign_france",
      rule = "missions",
      target = 5,
      missions = campaign "fra",
      difficulty = 0,
   },
   {
      id = "campaign_ukraine",
      rule = "missions",
      target = 5,
      missions = campaign "ukr",
      difficulty = 0,
   },
   {
      id = "campaign_russia",
      rule = "missions",
      target = 5,
      missions = campaign "rus",
      difficulty = 0,
   },
   -- The hardest campaign difficulty, Very Hard.
   {
      id = "campaign_austria_hardest",
      rule = "missions",
      target = 5,
      missions = campaign "aus",
      difficulty = 3,
   },
   {
      id = "campaign_england_hardest",
      rule = "missions",
      target = 5,
      missions = campaign "eng",
      difficulty = 3,
   },
   {
      id = "campaign_france_hardest",
      rule = "missions",
      target = 5,
      missions = campaign "fra",
      difficulty = 3,
   },
   {
      id = "campaign_ukraine_hardest",
      rule = "missions",
      target = 5,
      missions = campaign "ukr",
      difficulty = 3,
   },
   {
      id = "campaign_russia_hardest",
      rule = "missions",
      target = 5,
      missions = campaign "rus",
      difficulty = 3,
   },
   {
      id = "win_against_2_impossible",
      rule = "wins_against_impossible",
      target = 1,
      count = 2,
      bots = IMPOSSIBLE,
   },
   {
      id = "win_against_4_impossible",
      rule = "wins_against_impossible",
      target = 1,
      count = 4,
      bots = IMPOSSIBLE,
   },
   {
      id = "win_against_6_impossible",
      rule = "wins_against_impossible",
      target = 1,
      count = 6,
      bots = IMPOSSIBLE,
   },
   { id = "water_win_1", rule = "water_wins", target = 1, shapes = WATER },
   { id = "water_win_10", rule = "water_wins", target = 10, shapes = WATER },
   { id = "water_win_100", rule = "water_wins", target = 100, shapes = WATER },
   {
      id = "eighteenth_century",
      rule = "research",
      target = 1,
      researches = { "cen.1" },
      except_resources = RICH,
   },
   {
      id = "million_gathered",
      rule = "gathered",
      target = 1,
      amount = 1000000,
      minutes = 20,
      except_resources = RICH,
   },
   {
      id = "eighteenth_century_fast",
      rule = "research",
      target = 1,
      researches = { "cen.1" },
      minutes = 20,
      except_resources = RICH,
   },
   {
      id = "all_upgrades",
      rule = "research",
      target = 40,
      researches = all_upgrades(),
      except_resources = RICH,
   },
   {
      id = "mine_capacity",
      rule = "upgrade",
      target = 1,
      effects = { "MineCapacity" },
      level = 6,
      except_resources = RICH,
   },
   { id = "win_with_ai_ally", rule = "wins_with_ai_ally", target = 1 },
   { id = "lose_10", rule = "losses", target = 10 },
   { id = "million_sold", rule = "sold", target = 1, amount = 1000000, except_resources = RICH },
   { id = "mercenary_dragoons", rule = "built", target = 100, objects = { "dragoon18dip" } },
   {
      id = "pikeman_upgrades",
      rule = "unit_upgrades",
      target = 1,
      units = { "pikeman", "pikemanpol", "pikemantur", "pikemanrus" },
      level = 3,
   },
   {
      id = "serdiuk_upgrades",
      rule = "upgrade",
      target = 1,
      effects = { "Damage" },
      units = { "serdiuk" },
      level = 5,
   },
   {
      id = "firepower_upgrades",
      rule = "research",
      target = 4,
      researches = { "aca.12", "aca.13", "aca.14", "aca.15" },
      except_resources = RICH,
   },
   {
      id = "cavalry_upgrades",
      rule = "research",
      target = 2,
      researches = { "bla.3", "bla.5" },
      except_resources = RICH,
   },
   { id = "mill_upgrade", rule = "research", target = 1, researches = { "mil.1" } },
   {
      id = "fortification_upgrades",
      rule = "research",
      target = 3,
      researches = { "aca.9", "aca.11", "bla.2" },
      except_resources = RICH,
   },
   { id = "cannons", rule = "built", target = 20, usages = { "Cannon" } },
   { id = "mortars", rule = "built", target = 50, usages = { "SuperMortar" } },
   { id = "battleship", rule = "built", target = 1, usages = { "Battleship" } },
   { id = "balloon", rule = "upgrade", target = 1, effects = { "Balloon" } },
   { id = "fishing_boats", rule = "built", target = 100, usages = { "Fisher" } },
   {
      id = "hussar_upgrades",
      rule = "unit_upgrades",
      target = 1,
      units = { "wingedhussar" },
      level = 6,
   },
   { id = "first_squad", rule = "squads_formed", target = 1 },
   { id = "population_2000", rule = "population", target = 2000 },
   { id = "population_4000", rule = "population", target = 4000 },
   {
      id = "priests",
      rule = "built",
      target = 50,
      objects = { "priest", "pope", "mullah", "padre" },
   },
   { id = "towers", rule = "built", target = 10, usages = { "Tower" }, except_resources = RICH },
   { id = "walls", rule = "built", target = 50, usages = { "HardWall" } },
   {
      id = "gathering_upgrades",
      rule = "research",
      target = 3,
      researches = { "aca.8", "aca.23", "aca.24" },
      except_resources = RICH,
   },
   { id = "long_win", rule = "long_wins", target = 1, minutes = 60 },
   { id = "mercenary_archers", rule = "built", target = 500, objects = { "archerdip" } },
   {
      id = "mercenary_light_infantry",
      rule = "built",
      target = 500,
      objects = { "lightinfantrydip" },
   },
   { id = "mercenary_sich_cossacks", rule = "built", target = 50, objects = { "cossacksichdip" } },
   {
      id = "tower_upgrades",
      rule = "upgrade",
      target = 1,
      effects = { "HostAttackPausePercent" },
      level = 5,
   },
   {
      id = "roundshier_upgrades",
      rule = "unit_upgrades",
      target = 1,
      units = { "roundshier" },
      level = 3,
   },
   { id = "royal_musketeers", rule = "built", target = 100, objects = { "kingmusketeer" } },
   { id = "highlanders", rule = "built", target = 200, objects = { "highlander" } },
   { id = "vityazi", rule = "built", target = 200, objects = { "vityaz" } },
   { id = "hetmans", rule = "built", target = 3, objects = { "hetman" } },
   {
      id = "town_centres",
      rule = "built",
      target = 5,
      usages = { "Center" },
      except_resources = RICH,
   },
   { id = "houses", rule = "built", target = 100, usages = { "Farm" }, except_resources = RICH },
   { id = "swedish_reiters", rule = "built", target = 200, objects = { "reiterswe" } },
   { id = "prussian_musketeers", rule = "built", target = 200, objects = { "musketeer18pru" } },
   { id = "janissaries", rule = "built", target = 200, objects = { "jannisary" } },
   { id = "archers", rule = "built", target = 1000, usages = { "Archer" } },
   { id = "croats", rule = "built", target = 200, objects = { "croat" } },
   { id = "squad_reinforcements", rule = "squads_refilled", target = 10 },
   { id = "conqueror", rule = "centre_nations", target = 1, count = 2 },
   { id = "buildings_burnt_10", rule = "buildings_burnt", target = 10 },
   { id = "buildings_burnt_100", rule = "buildings_burnt", target = 100 },
   { id = "barracks", rule = "built", target = 5, suffixes = { "ba2" }, except_resources = RICH },
   { id = "ports", rule = "built", target = 10, usages = { "Port" }, except_resources = RICH },
   { id = "tutorial_1", rule = "missions", target = 1, missions = { "tutmis1" }, difficulty = 0 },
   { id = "tutorial_2", rule = "missions", target = 1, missions = { "tutmis2" }, difficulty = 0 },
   { id = "secret_places", rule = "mission_tags", target = 10, tags = { "78" } },
   { id = "mercy", rule = "mission_tags", target = 5, tags = { "79" } },
   { id = "cruelty", rule = "mission_tags", target = 5, tags = { "80" } },
   { id = "treasure_chest", rule = "mission_tags", target = 1, tags = { "81" } },
   { id = "hired_brigands", rule = "mission_tags", target = 1, tags = { "82" } },
   { id = "england_1_militia", rule = "mission_tags", target = 1, tags = { "83" } },
   { id = "england_2_peasant", rule = "mission_tags", target = 1, tags = { "84" } },
   { id = "austria_1_wagon_train", rule = "mission_tags", target = 1, tags = { "85" } },
   { id = "austria_2_garrisons", rule = "mission_tags", target = 1, tags = { "86" } },
   { id = "austria_3_mantua", rule = "mission_tags", target = 1, tags = { "87" } },
   { id = "france_1_captured_ship", rule = "mission_tags", target = 1, tags = { "88" } },
   { id = "france_2_respect", rule = "mission_tags", target = 1, tags = { "89" } },
   { id = "france_2_captives", rule = "mission_tags", target = 1, tags = { "90" } },
   { id = "france_3_palermo", rule = "mission_tags", target = 1, tags = { "91" } },
   { id = "ukraine_1_captives", rule = "mission_tags", target = 1, tags = { "92" } },
   { id = "ukraine_1_fortresses", rule = "mission_tags", target = 1, tags = { "93" } },
   { id = "ukraine_2_weissenstein", rule = "mission_tags", target = 1, tags = { "94" } },
   { id = "ukraine_3_kafa", rule = "mission_tags", target = 1, tags = { "95" } },
   { id = "ukraine_4_stealth", rule = "mission_tags", target = 1, tags = { "96" } },
   { id = "ukraine_5_bodyguards", rule = "mission_tags", target = 1, tags = { "97" } },
   { id = "russia_1_oryol", rule = "mission_tags", target = 1, tags = { "98" } },
   { id = "russia_2_wagon_trains", rule = "mission_tags", target = 1, tags = { "99" } },
   { id = "russia_3_besiegers", rule = "mission_tags", target = 1, tags = { "100" } },
   { id = "russia_4_blitzkrieg", rule = "mission_tags", target = 1, tags = { "101" } },
   { id = "tutorial_execution", rule = "mission_tags", target = 1, tags = { "102" } },
   { id = "tutorial_retirement", rule = "mission_tags", target = 1, tags = { "103" } },
}

return ACHIEVEMENTS
