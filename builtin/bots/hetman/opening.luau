--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The starting plan: how the game is opened. It is made once, at the first
-- think, from the match's setup: a row picked by the starting resources
-- and the peace time, then changed by the match's rules, so a rule that
-- takes a building or a trade away takes it out of the plan and puts in
-- what does its work. The modules that open the game read the town's
-- order, the first trades and the hands' shares from the plan.
local personality = require "@pkg/strategy/personality"
local sea = require "@pkg/naval/sea"
local levels = require "@pkg/levels"
local Enums = require "@lib/enums"
local Resource = Enums.ResourceKind
local world = require "@pkg/world"
type Point = world.Point

local ROLE = world.ROLE

-- A step is met once so many of the role stand or are being built; one
-- with a minute waits for it.
export type Step = { role: number, count: number, minute: number? }
-- A trade sells what the stock has of a resource over what it keeps.
export type Trade = { sell: C3ResourceKind, buy: C3ResourceKind, keep: number }

export type Plan = {
   -- The town and its mines, in order.
   steps: { Step },
   -- The trades of the first market think.
   trades: { Trade },
   -- The hands a town centre's site gets.
   center_hands: number,
   second_mill_minute: number,
   -- The most of the peasants in mines.
   miner_share: number,
   -- The share of the hands outside the mines on wood and on stone, and the
   -- minute they start: before it every hand is on food, and wood and
   -- stone are bought.
   wood_minute: number,
   wood_share: number,
   stone_share: number,
   -- The gold kept when mercenaries are hired.
   mercenary_gold: number,
   -- The most of each building that trains soldiers an idle bank buys, by
   -- role, past the plan's steps: one more of a role whenever all it has
   -- are busy and the stock pays for it.
   lines_most: { [number]: number },
   -- The times the army must outweigh every enemy's together before it goes.
   outweigh: number?,
}

local function step(role: number, count: number, minute: number?): Step
   return { role = role, count = count, minute = minute }
end

local SECOND_MILL_MINUTE = 8.75

local PLANS: { [string]: Plan } = {
   -- 5,000 of everything and no peace time: an enemy can stand at the town
   -- in the fourth minute. Two town centres at once, the barracks inside
   -- the first minute, the academy and the diplomatic centre right behind
   -- them, paid for by the starting coal and iron. Wood and stone are cut
   -- from the start, for the town and the lines they build; the market
   -- adds what the starting coal and iron buy. The plan names two barracks; the ones
   -- after them come as the country's prices let them (economy/build.luau).
   -- The mines of the later minutes are for a game that lasts: a miner
   -- digs several times the gold a farmer's food buys, and the market
   -- takes only so much food a minute.
   ["five-thousand"] = {
      steps = {
         step(ROLE.center, 2),
         step(ROLE.mill, 1),
         step(ROLE.smith, 1),
         step(ROLE.store, 1),
         step(ROLE.barracks, 1),
         step(ROLE.market, 1),
         step(ROLE.academy, 1),
         step(ROLE.barracks, 2),
         step(ROLE.gold_mine, 2),
         step(ROLE.diplomacy, 1),
         step(ROLE.gold_mine, 3),
         step(ROLE.iron_mine, 1),
         step(ROLE.stable, 1),
         step(ROLE.stable, 2, 6),
         step(ROLE.gold_mine, 4, 7),
         step(ROLE.coal_mine, 1, 10),
         step(ROLE.iron_mine, 2, 12),
         step(ROLE.depot, 1, 18),
         step(ROLE.gold_mine, 5, 14),
         step(ROLE.coal_mine, 2, 16),
         step(ROLE.gold_mine, 6, 20),
         step(ROLE.iron_mine, 3, 20),
      },
      trades = {
         { sell = Resource.Coal, buy = Resource.Wood, keep = 0 },
         { sell = Resource.Iron, buy = Resource.Stone, keep = 1500 },
      },
      center_hands = 9,
      second_mill_minute = SECOND_MILL_MINUTE,
      miner_share = 0.3,
      wood_minute = 0,
      wood_share = 0.25,
      stone_share = 0.1,
      mercenary_gold = 500,
      lines_most = {},
   },
   -- 5,000 with peace time: nothing military is needed early, so the mines
   -- and a third town centre come before the barracks, and the army is
   -- raised for the minute the peace ends.
   ["five-thousand-peace"] = {
      steps = {
         step(ROLE.center, 2),
         step(ROLE.mill, 1),
         step(ROLE.store, 1),
         step(ROLE.market, 1),
         step(ROLE.gold_mine, 3),
         step(ROLE.center, 3),
         step(ROLE.smith, 1),
         step(ROLE.barracks, 1),
         step(ROLE.gold_mine, 4),
         step(ROLE.iron_mine, 1),
         step(ROLE.academy, 1),
         step(ROLE.barracks, 2),
         step(ROLE.stable, 1),
         step(ROLE.coal_mine, 2, 5),
         step(ROLE.iron_mine, 2, 6),
         step(ROLE.diplomacy, 1, 6),
         step(ROLE.stable, 2, 7),
         step(ROLE.depot, 1, 10),
         step(ROLE.gold_mine, 5, 12),
         step(ROLE.iron_mine, 3, 14),
         step(ROLE.gold_mine, 6, 16),
         step(ROLE.coal_mine, 3, 18),
      },
      trades = {
         { sell = Resource.Coal, buy = Resource.Wood, keep = 0 },
         { sell = Resource.Iron, buy = Resource.Stone, keep = 1500 },
      },
      center_hands = 9,
      second_mill_minute = SECOND_MILL_MINUTE,
      miner_share = 0.35,
      wood_minute = 6,
      wood_share = 0.2,
      stone_share = 0,
      mercenary_gold = 500,
      lines_most = {},
   },
   -- 1,000 of everything: one town centre and a gold mine at once, wood cut
   -- from the start. The second town centre comes before any second
   -- line: one centre trains half the peasants two do, and at this start
   -- the peasants are what everything else waits for.
   ["thousand"] = {
      steps = {
         step(ROLE.center, 1),
         step(ROLE.mill, 1),
         step(ROLE.gold_mine, 1),
         step(ROLE.store, 1),
         step(ROLE.market, 1),
         step(ROLE.smith, 1),
         step(ROLE.barracks, 1),
         step(ROLE.iron_mine, 1),
         step(ROLE.gold_mine, 2),
         step(ROLE.center, 2),
         step(ROLE.gold_mine, 3),
         step(ROLE.stable, 1, 3),
         step(ROLE.barracks, 2, 5),
         step(ROLE.academy, 1, 5),
         step(ROLE.diplomacy, 1, 7),
         step(ROLE.coal_mine, 1, 12),
         step(ROLE.depot, 1, 20),
      },
      trades = { { sell = Resource.Coal, buy = Resource.Food, keep = 0 } },
      center_hands = 12,
      second_mill_minute = SECOND_MILL_MINUTE,
      miner_share = 0.3,
      wood_minute = 0,
      wood_share = 0.3,
      stone_share = 0.1,
      mercenary_gold = 300,
      lines_most = {},
   },
   -- More than can be spent: no mill, storehouse or market early; town
   -- centres, every line and the guns at once.
   ["millions"] = {
      steps = {
         step(ROLE.center, 4),
         step(ROLE.smith, 1),
         step(ROLE.barracks, 1),
         step(ROLE.academy, 1),
         step(ROLE.barracks, 3),
         step(ROLE.diplomacy, 1),
         step(ROLE.stable, 2),
         step(ROLE.depot, 2),
         step(ROLE.mill, 1),
         step(ROLE.store, 1),
         step(ROLE.market, 1),
         step(ROLE.gold_mine, 2),
         step(ROLE.iron_mine, 1),
         step(ROLE.coal_mine, 1),
      },
      trades = {},
      center_hands = 4,
      second_mill_minute = SECOND_MILL_MINUTE,
      miner_share = 0.3,
      wood_minute = math.huge,
      wood_share = 0,
      stone_share = 0,
      mercenary_gold = 500,
      lines_most = {
         [ROLE.barracks] = 5,
         [ROLE.stable] = 8,
         [ROLE.diplomacy] = 4,
         [ROLE.depot] = 3,
      },
      outweigh = 1.2,
   },
}

-- The starting food under which the start is the thousand's, and from which
-- it is the millions'; the peace time from which the peace plan is played.
local THOUSAND = 3000
-- The food of the default start: a start under it is a low start.
local DEFAULT = 5000
local MILLIONS = 50000
local PEACE_MINUTES = 8

local opening = {
   doctrine = "pressure17" :: personality.Doctrine,
   name = "five-thousand",
   plan = PLANS["five-thousand"],
   -- The setup the plan was made for.
   peace_minutes = 0,
   islands = false,
   -- No enemy starts on the home landmass: the sea keeps every army away
   -- as a peace time would, until the ferries come.
   apart = false,
   players = 0,
   -- The food the seat started with: what a module keeps back of the
   -- stock is a share of it, since a low start never has a high one's
   -- spare. A start under the default one is a low start.
   food = 0,
   low = false,
   -- The match's rules by key, and what they leave:
   -- mercenaries to hire, a market to trade at, guns to cast, towers to
   -- raise.
   rules = {} :: { [string]: string },
   mercenaries = true,
   market = true,
   cannons = true,
   towers = true,
   -- The most units the match's rules let a player have; none by default.
   limit = math.huge,
}

-- Without a market nothing is bought: wood and stone are cut from the
-- start by these shares of the hands.
local MARKETLESS_WOOD = 0.25
local MARKETLESS_STONE = 0.1
-- Without mercenaries their gold raises a third stable from this minute.
local HIRELESS_STABLE = 8
-- Without a market gold comes from the mines alone: so many gold mines,
-- and this share of the peasants in the mines.
local MARKETLESS_MINES = 6
local MARKETLESS_MINERS = 0.45

-- Where no enemy starts on the home landmass, the port and the depot every
-- ship of it needs go up right after this step of the plan, so the fleet
-- and the first ferry stand when an army on land would first come. A low
-- start raises its second town centre first: the peasants it trains are
-- what the ships and the army both wait for.
local APART_PORT_AFTER = { role = ROLE.market, count = 1 }
local LOW_APART_PORT_AFTER = { role = ROLE.center, count = 2 }
local APART_THIRD_BARRACKS = 12
local APART_WOOD_MINUTE = 3
local APART_WOOD_SHARE = 0.3

-- At a thousand on land with no long peace the stable goes up right after
-- the first barracks, before the second town centre: the riders raid while
-- the enemy's peasants stand unguarded (war/strategy's pressure plan).
local PRESSURE_STABLE_AFTER = { role = ROLE.barracks, count = 1 }

-- The plan a row becomes under the match's rules.
local function derive(row: Plan): Plan
   local steps: { Step } = {}
   for _, one in row.steps do
      local played = (one.role ~= ROLE.diplomacy or opening.mercenaries)
         and (one.role ~= ROLE.market or opening.market)
         and (one.role ~= ROLE.depot or opening.cannons)
      if played then
         steps[#steps + 1] = one
      end
   end
   if
      opening.name == "thousand"
      and not opening.apart
      and opening.peace_minutes < PEACE_MINUTES
   then
      for index, one in steps do
         if one.role == ROLE.stable and one.count == 1 then
            table.remove(steps, index)
            break
         end
      end
      for index, one in steps do
         if one.role == PRESSURE_STABLE_AFTER.role and one.count == PRESSURE_STABLE_AFTER.count then
            table.insert(steps, index + 1, step(ROLE.stable, 1))
            break
         end
      end
   end
   local plan = table.clone(row)
   plan.steps = steps
   if not opening.mercenaries then
      plan.mercenary_gold = 0
      steps[#steps + 1] = step(ROLE.stable, 3, HIRELESS_STABLE)
   end
   if not opening.market then
      plan.trades = {}
      plan.wood_minute = 0
      plan.wood_share = math.max(plan.wood_share, MARKETLESS_WOOD)
      plan.stone_share = math.max(plan.stone_share, MARKETLESS_STONE)
      plan.miner_share = math.max(plan.miner_share, MARKETLESS_MINERS)
      steps[#steps + 1] = step(ROLE.gold_mine, MARKETLESS_MINES, 4)
   end
   if levels.market ~= "full" then
      plan.trades = {}
      plan.wood_minute = 0
      plan.wood_share = math.max(plan.wood_share, MARKETLESS_WOOD)
      plan.stone_share = math.max(plan.stone_share, MARKETLESS_STONE)
   end
   if levels.mercenaries == 0 then
      plan.mercenary_gold = 0
   end
   -- Move an existing legal step, preserving disabled buildings and
   -- low-stock prerequisites. The doctrine changes the first investment.
   local function prioritize(role: number, after: number, count: number?, minute: number?)
      local at, found = 0, 0
      for index, item in steps do
         if item.role == after and at == 0 then
            at = index
         end
         if item.role == role and item.count == (count or 1) then
            found = index
         end
      end
      if at > 0 and found > at then
         local item = table.remove(steps, found)
         if item then
            table.insert(steps, at + 1, step(item.role, item.count, minute))
         end
      end
   end
   if not opening.apart and not sea.provisional and opening.name ~= "millions" then
      if opening.doctrine == "mounted_disruption" then
         if opening.name == "five-thousand" and opening.mercenaries and levels.mercenaries > 0 then
            -- Hire the first riders while the stable comes up. Spending
            -- the opening exchange on a stable first can leave the town
            -- without either a raiding party or enough foot to screen it.
            prioritize(ROLE.diplomacy, ROLE.academy)
            prioritize(ROLE.stable, ROLE.diplomacy, 1, 3.5)
         else
            prioritize(ROLE.stable, ROLE.barracks)
         end
         prioritize(ROLE.market, ROLE.smith)
         plan.wood_share = math.max(plan.wood_share, 0.3)
      elseif opening.doctrine == "protected_boom" then
         prioritize(ROLE.store, ROLE.center)
         prioritize(ROLE.market, ROLE.store)
         prioritize(ROLE.gold_mine, ROLE.market, 2)
         plan.miner_share = math.max(plan.miner_share, 0.38)
         plan.second_mill_minute = math.min(plan.second_mill_minute, 5)
      elseif opening.doctrine == "transition18" then
         prioritize(ROLE.market, ROLE.mill)
         prioritize(ROLE.academy, ROLE.barracks)
         prioritize(ROLE.gold_mine, ROLE.academy, 2)
         plan.stone_share = math.max(plan.stone_share, 0.18)
         plan.miner_share = math.max(plan.miner_share, 0.35)
      elseif opening.peace_minutes < PEACE_MINUTES then
         prioritize(ROLE.smith, ROLE.center)
         prioritize(ROLE.barracks, ROLE.smith)
         if opening.name == "five-thousand" and opening.mercenaries and levels.mercenaries > 0 then
            -- Exchange the starting ore before spending timber on more.
            prioritize(ROLE.market, ROLE.barracks)
            prioritize(ROLE.diplomacy, ROLE.academy)
         else
            prioritize(ROLE.iron_mine, ROLE.barracks)
         end
      end
   end
   if opening.apart or sea.provisional then
      -- A third town centre where the row stops at two, after the second.
      local centers = 0
      for _, one in steps do
         if one.role == ROLE.center then
            centers = math.max(centers, one.count)
         end
      end
      if opening.apart and centers == 2 then
         for index, one in steps do
            if one.role == ROLE.center and one.count == 2 then
               table.insert(steps, index + 1, step(ROLE.center, 3))
               break
            end
         end
      end
      -- Ships are built of wood: it is cut from early on.
      plan.wood_minute = math.min(plan.wood_minute, APART_WOOD_MINUTE)
      plan.wood_share = math.max(plan.wood_share, APART_WOOD_SHARE)
      -- The army crosses whole, so it is raised by a third barracks: the
      -- long peace's two leave the food of the islands lying unspent.
      if opening.apart then
         steps[#steps + 1] = step(ROLE.barracks, 3, APART_THIRD_BARRACKS)
      end
      local after = if opening.low then LOW_APART_PORT_AFTER else APART_PORT_AFTER
      for index, one in steps do
         if one.role == after.role and one.count == after.count then
            table.insert(steps, index + 1, step(ROLE.depot, 1))
            table.insert(steps, index + 1, step(ROLE.port, 1))
            break
         end
      end
   end
   return plan
end

local picked, recon = false, false
local starting_food: number?

export type Saved = { food: number, name: string, doctrine: personality.Doctrine }
local restored: Saved?

function opening.save(): Saved?
   if not picked or not starting_food then
      return restored
   end
   return { food = starting_food, name = opening.name, doctrine = opening.doctrine }
end

function opening.load(saved: Saved)
   starting_food, restored = saved.food, saved
end

-- Fixed presets describe the common stock before food consumption and
-- staggered seat turns. A random or map grant is known only by observation.
local function founding_food(): number
   local selected = opening.rules["resources"]
   for _, row in c3.data.presets.resources do
      if row.id == selected or (not selected and row.default) then
         if row.kind == Enums.ResourcePresetKind.Amount then
            return row.amount
         end
         break
      end
   end
   return world.stock[Resource.Food] or 0
end

function opening.think()
   if picked then
      if opening.apart ~= sea.cut or recon ~= sea.provisional then
         opening.apart, recon = sea.cut, sea.provisional
         opening.islands = next(sea.across) ~= nil
         opening.plan = derive(PLANS[opening.name])
      end
      return
   end
   picked = true
   opening.islands = next(sea.across) ~= nil
   opening.apart, recon = sea.cut, sea.provisional
   opening.peace_minutes = c3.rules.peace_end_tick / c3.turn().ticks_per_second / 60
   opening.rules = c3.rules.settings
   local dip, guns = opening.rules["market-dip"] or "default", opening.rules["cannons"] or "default"
   opening.mercenaries = dip ~= "no-dip" and dip ~= "no-both"
   opening.market = dip ~= "no-market" and dip ~= "no-both"
   opening.cannons = guns ~= "no-cannons-towers-walls"
      and guns ~= "no-cannons-towers-walls-toughness"
   opening.towers = opening.cannons
   local limit = opening.rules["limit"]
   for _, row in c3.data.presets.population_limits do
      if row.id == limit and row.units > 0 then
         opening.limit = row.units
      end
   end
   opening.players = 1 + #world.opponents + world.ally_count
   local food = starting_food or founding_food()
   starting_food = food
   opening.food = food
   opening.low = food < DEFAULT
   -- Finding an enemy across the sea changes the crossing steps. A
   -- reload must not also switch the town to a different opening row.
   if restored then
      opening.name = restored.name
   elseif food >= MILLIONS then
      opening.name = "millions"
   elseif food < THOUSAND then
      opening.name = "thousand"
   elseif opening.peace_minutes >= PEACE_MINUTES or opening.apart then
      opening.name = "five-thousand-peace"
   else
      opening.name = "five-thousand"
   end
   opening.doctrine = if restored
      then restored.doctrine
      else personality.opening(
         world.country,
         opening.peace_minutes,
         opening.apart or sea.provisional,
         opening.low
      )
   opening.plan = derive(PLANS[opening.name])
   c3.report("opening", {
      plan = opening.name,
      doctrine = opening.doctrine,
      peace = opening.peace_minutes,
      islands = opening.islands,
      apart = opening.apart,
      players = opening.players,
      peasants = #world.peasants,
      food = food,
      mercenaries = opening.mercenaries,
      market = opening.market,
      cannons = opening.cannons,
      towers = opening.towers,
   })
end

return opening
