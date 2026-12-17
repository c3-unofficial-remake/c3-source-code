--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The think's budget. Goals spend in the order the think asks them; a goal
-- that waits for its price reserves it, so what comes after cannot spend it
-- away. Nothing is held from one think to the next: a reservation lasts as
-- long as its goal keeps asking.

local treasury = require "@pkg/economy/treasury"
local world = require "@pkg/world"

local plan = {
   budget = {} :: { [C3ResourceKind]: number },
   -- What the goals of this think could not pay, by resource, and the goal
   -- that lacks the most of each.
   lacking = {} :: { [C3ResourceKind]: number },
   lacker = {} :: { [C3ResourceKind]: string },
}

local most: { [C3ResourceKind]: number } = {}

function plan.begin(stock: { [C3ResourceKind]: number })
   for kind in stock do
      plan.budget[kind] = treasury.available(kind)
   end
   table.clear(plan.lacking)
   table.clear(plan.lacker)
   table.clear(most)
   for kind, amount in stock do
      local operating = treasury.operating[kind] or 0
      local shortage = operating + (treasury.capital[kind] or 0) - amount
      if shortage > 0 then
         plan.lacking[kind] = shortage
         plan.lacker[kind] = if amount < operating then "operating reserve" else "town centre"
         most[kind] = shortage
      end
   end
end

-- Housing that the active lines already need is part of the town's
-- expansion, and so are the ferries an army waits for where the sea is the
-- only way to the enemy. Transfer just the missing part of its price from
-- the centre fund; upkeep and the orders already budgeted this think remain
-- covered.
function plan.draw_capital(costs: { Cost }): boolean
   for _, cost in costs do
      local cash = math.max(0, (world.stock[cost.kind] or 0) - (treasury.operating[cost.kind] or 0))
      local saved = math.min(cash, treasury.capital[cost.kind] or 0)
      if (plan.budget[cost.kind] or 0) + saved < cost.amount then
         return false
      end
   end
   for _, cost in costs do
      local missing = math.max(0, cost.amount - (plan.budget[cost.kind] or 0))
      if missing > 0 then
         treasury.capital[cost.kind] -= missing
         plan.budget[cost.kind] += missing
      end
   end
   return true
end

-- Notes what a price lacks of the budget, and for what.
function plan.lack(costs: { Cost? }, times: number?, goal: string?)
   for _, cost in costs do
      local missing = cost and cost.amount * (times or 1) - math.max(0, plan.budget[cost.kind] or 0)
         or 0
      if cost and missing > 0 then
         plan.lacking[cost.kind] = (plan.lacking[cost.kind] or 0) + missing
         if missing > (most[cost.kind] or 0) then
            most[cost.kind], plan.lacker[cost.kind] = missing, goal or ""
         end
      end
   end
end

function plan.affords(costs: { Cost? }, times: number?): boolean
   for _, cost in costs do
      if cost and (plan.budget[cost.kind] or 0) < cost.amount * (times or 1) then
         return false
      end
   end
   return true
end

-- Takes the price out of the budget, whether it is spent now or kept for a
-- goal that waits.
function plan.take(costs: { Cost? }, times: number?)
   for _, cost in costs do
      if cost then
         plan.budget[cost.kind] = (plan.budget[cost.kind] or 0) - cost.amount * (times or 1)
      end
   end
end

return plan
