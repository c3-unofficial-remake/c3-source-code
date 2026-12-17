--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The operating balance pays upkeep between deliveries. A separate balance
-- saves towards the actual price of the next town centre on surveyed land.
local Enums = require "@lib/enums"
local Resource = Enums.ResourceKind
local intel = require "@pkg/war/intel"
local world = require "@pkg/world"
type Amounts = { [C3ResourceKind]: number }
local treasury = { operating = {} :: Amounts, income = {} :: Amounts, capital = {} :: Amounts }
local SAMPLE = 15
local last = -math.huge
local previous: Amounts = {}
local deliveries: Amounts = {}
-- The stock delta is a noisy observation. Smooth it over several samples so
-- a market sale or a mine handoff cannot make the next age/build decision
-- oscillate on one turn's incidental spending.
local confidence: { [C3ResourceKind]: number } = {}
local spending: Amounts = {}
for _, rule in c3.data.rules.gathering do
   deliveries[rule.resource] = math.max(1, rule.portion)
end

-- The catalog expresses upkeep per 20,000 original frames, at 32 frames/s.
local UPKEEP_PER_SECOND = 32 / 20000
function treasury.observe()
   if world.seconds - last < SAMPLE then
      return
   end
   local elapsed = world.seconds - last
   last = world.seconds
   local seen: { [string]: boolean } = {}
   for _, unit in world.own do
      seen[unit.definition] = true
   end
   local upkeep: Amounts = {}
   local mouths = 0
   for name in seen do
      local fact = world.fact_of(name)
      local data = c3.data.definitions[name]
      if not fact or not data then
         continue
      end
      local count = c3.own.count(name).completed
      for _, cost in fact.upkeep do
         upkeep[cost.kind] = (upkeep[cost.kind] or 0) + count * cost.amount
      end
      if not fact.building and not data.object.economy.no_hunger then
         mouths += count
      end
   end
   upkeep[Resource.Food] = (upkeep[Resource.Food] or 0) + mouths * c3.data.rules.food_per_unit
   local jobs = world.economy.peasants
   local workers: Amounts = if jobs
      then {
         [Resource.Food] = jobs.food,
         [Resource.Wood] = jobs.wood,
         [Resource.Stone] = jobs.stone,
         [Resource.Gold] = jobs.gold,
         [Resource.Iron] = jobs.iron,
         [Resource.Coal] = jobs.coal,
      }
      else {}
   -- Interior workers have no active gather order. The mine itself
   -- supplies the metal and crew count for the production estimate.
   for _, role in { world.ROLE.gold_mine, world.ROLE.coal_mine, world.ROLE.iron_mine } do
      for _, host in world.standing(role) do
         local fact = world.fact(host)
         local metal = fact and fact.mine_resource
         if metal and host.mine then
            workers[metal] = (workers[metal] or 0) + host.mine.occupants
         end
      end
   end
   local supply: Amounts = {}
   for _, definition in world.endless do
      local product = world.fact_of(definition)
      if product then
         for _, cost in product.base_costs do
            supply[cost.kind] = (supply[cost.kind] or 0) + cost.amount
         end
      end
   end
   local coal, iron = intel.front_ammunition()
   supply[Resource.Iron] = math.max(supply[Resource.Iron] or 0, iron)
   supply[Resource.Coal] = math.max(supply[Resource.Coal] or 0, coal)
   local age = math.min(1, world.minutes / 30)
   local horizon = SAMPLE * (1 + age)
   for kind, stock in world.stock do
      local wages = (upkeep[kind] or 0) * UPKEEP_PER_SECOND
      local lot = deliveries[kind] or 1
      local hands = workers[kind] or 0
      -- Stock differences see deliveries net of purchases. Bound a sale or
      -- capture windfall by what the staffed sites could have delivered.
      local gain = if previous[kind] then (stock - previous[kind]) / elapsed + wages else 0
      -- A negative delta is usually a purchase or a project payment. Do not
      -- erase the production forecast because of it, but let repeated
      -- negative deltas lower confidence and the spendable operating headroom.
      local bounded = math.clamp(gain, -hands * lot, hands * lot)
      local prior = treasury.income[kind] or 0
      spending[kind] = (spending[kind] or 0) * 0.7 + math.max(0, -gain) * 0.3 + wages * 0.3
      local flow = prior == 0 and math.max(0, bounded) or prior * 0.7 + math.max(0, bounded) * 0.3
      local certainty = confidence[kind] or 0
      certainty = math.clamp(certainty + (if bounded >= 0 then 0.08 else -0.05), 0, 1)
      confidence[kind] = certainty
      treasury.income[kind] = flow
      local target =
         math.ceil(wages * horizon + flow * horizon + age * math.max(lot, supply[kind] or 0))
      treasury.operating[kind] = if world.built(world.ROLE.center) > 0 then target else 0
      previous[kind] = stock
   end
end

-- Production expected over a short horizon. The confidence factor prevents
-- a fresh seat from spending an income stream it has not observed yet.
function treasury.forecast(kind: C3ResourceKind, seconds: number): number
   local observed = treasury.income[kind] or 0
   return math.max(0, observed * math.max(0, seconds) * (confidence[kind] or 0))
end

-- A sustained draw on an abundant stock can overtake its current income.
function treasury.shortfall(kind: C3ResourceKind, seconds: number): number
   local due = (treasury.operating[kind] or 0) + seconds * (spending[kind] or 0)
   return due - (world.stock[kind] or 0) - treasury.forecast(kind, seconds)
end

-- Deposit a share of the uncommitted stock per saving interval. A small
-- standing stock can finance a project over several intervals while current
-- recruitment and research still have funds on the way there.
function treasury.save_for(costs: { Cost }, elapsed: number, pace: number)
   local share = math.min(1, elapsed * pace / 90)
   for _, cost in costs do
      local cash = math.max(0, (world.stock[cost.kind] or 0) - (treasury.operating[cost.kind] or 0))
      local kept = math.min(cash, treasury.capital[cost.kind] or 0, cost.amount)
      local available = cash - kept
      -- Ask the market or gatherers for one instalment of a scarce
      -- material. An unpaid instalment cannot compound into a larger debt.
      local payment = math.ceil(math.max(cost.amount, available) * share)
      treasury.capital[cost.kind] = math.min(cost.amount, kept + payment)
   end
end

function treasury.available(kind: C3ResourceKind): number
   return math.max(
      0,
      (world.stock[kind] or 0) - (treasury.operating[kind] or 0) - (treasury.capital[kind] or 0)
   )
end

return treasury
