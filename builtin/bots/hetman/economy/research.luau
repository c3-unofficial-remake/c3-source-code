--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Research: what the own buildings offer. The harvest comes first, as it
-- pays back every minute after; then a gold mine's first level; then what
-- makes the units in the field hit harder and last longer. Every building
-- researches at once: a look starts, in that order, all that the budget
-- pays, one a building, and keeps the price of the first it cannot pay.
local Enums = require "@lib/enums"
local Effect = Enums.UpgradeEffectType
local Resource = Enums.ResourceKind
local world = require "@pkg/world"
local treasury = require "@pkg/economy/treasury"
local plan = require "@pkg/plan"
local workers = require "@pkg/economy/workers"
local build = require "@pkg/economy/build"
local age = require "@pkg/economy/age"
local market = require "@pkg/economy/market"
local intel = require "@pkg/war/intel"
local opening = require "@pkg/opening"
local levels = require "@pkg/levels"
local picture = require "@pkg/war/picture"

local sight = require "@pkg/war/sight"

local research = {
   -- The gold of the research that waits for its price. A reservation
   -- lasts a think (plan.luau) and the mercenaries are hired before the
   -- research is looked at, so the dear ones leave this much for it: an
   -- upgrade of the soldiers that stand is worth more than a few more of
   -- those hired.
   gold = 0,
}

-- Seconds between looks at the menus, and the effects wanted by their
-- worth, the lower the sooner. A mature island academy can spend its surplus.
local HARVEST = 1
local ADVANCE = 1.5
local LAND_SURVEY = 1.75
local MINE_INVESTMENT = 2
local MINE = 3
local WOOD = 4
local SURVEY = 5
local FIGHT = 6
local ACADEMY_SPARE = 7
local HEAL = 8
local WORTH: { [C3UpgradeEffectType]: number } = {
   [Effect.FoodEfficiency] = HARVEST,
   [Effect.FoodEfficiencyPercent] = HARVEST,
   [Effect.FieldLifePercent] = HARVEST,
   [Effect.MineCapacity] = MINE,
   [Effect.Balloon] = SURVEY,
   [Effect.WoodEfficiency] = WOOD,
   [Effect.WoodEfficiencyPercent] = WOOD,
   [Effect.StoneEfficiency] = WOOD,
   [Effect.StoneEfficiencyPercent] = WOOD,
   [Effect.Damage] = FIGHT,
   [Effect.DamagePercent] = FIGHT,
   [Effect.Protection] = FIGHT,
   [Effect.Shield] = FIGHT,
   [Effect.LifePercent] = FIGHT,
   [Effect.AttackPausePercent] = FIGHT,
   -- What a shot is worth: how far and how true it goes.
   [Effect.AttackRangePercent] = FIGHT,
   [Effect.AttackDispersionPercent] = FIGHT,
   -- And what makes the lines train the kind faster and cheaper.
   [Effect.BuildTimePercent] = FIGHT,
   [Effect.PricePercent] = FIGHT,
}
-- What a level of an upgrade that adds a number is taken to add to its
-- units' strength, as a share; one that adds a percent adds that, between
-- the bounds.
local PERCENT: { [C3UpgradeEffectType]: boolean } = {
   [Effect.DamagePercent] = true,
   [Effect.LifePercent] = true,
   [Effect.AttackPausePercent] = true,
   [Effect.AttackRangePercent] = true,
   [Effect.AttackDispersionPercent] = true,
   [Effect.BuildTimePercent] = true,
   [Effect.PricePercent] = true,
}
local LEVEL_GAIN = 0.08
local LEAST_GAIN = 0.05
local MOST_GAIN = 0.5
-- A mine is deepened once, the first level, from this minute: the later
-- levels cost more than they dig. What makes the units fight better waits
-- for its minute and leaves the lines this much food: the opening's food
-- is the peasants'. It does not wait long: the first levels of the foot's
-- attack and defence cost little, and foot without them loses a fight in
-- the sixth minute ten to one.
local MINE_LEVEL = 2
local MINE_MINUTE = 6
-- A gold mine is deepened a level further from its minute: sold food buys
-- less gold the more is sold, so gold is dug.
local GOLD_MINUTE = 9
local MINE_SAFE_REACH = 32
local MINE_PAYBACK_SECONDS = 780
-- Let peasants fill the new seats before diverting more of the treasury.
local MINE_STAFF_SECONDS = 90
-- The mine's authored output is credited across a 250-frame interval.
local MINE_OUTPUT_RATE = 32 / 250
local FIGHT_MINUTE = 1.5
-- The soldiers of a kind from which its upgrades are worth their price.
local FIELDED = 12
local FIGHT_FOOD = 700
-- And this much iron: a smith's upgrade takes the iron of seven hundred
-- pikemen at once, and every barracks stands until the mines dig it again.
local FIGHT_IRON = 1500
-- The gold an upgrade may cost for each soldier it improves and still be
-- waited for; a gun counts as so many soldiers. One dearer than that is
-- bought when the stock pays it as its turn comes, and never kept for:
-- its gold hires more than it improves.
local GOLD_A_HEAD = 8
local GUN_HEADS = 25

local personality = require "@pkg/strategy/personality"
local looked = -math.huge
local looking = false
local revealed = false
-- The research of each pass that waits for its price.
local waiting: { [number]: ResearchOption? } = {}
local advance_gold = 0
local drill_gold = 0
-- Building definitions whose menu lists no research.
local barren: { [string]: boolean } = {}

local function price(costs: { Cost }): number
   local sum = 0
   for _, cost in costs do
      sum += cost.amount
   end
   return sum
end

local function market_value(costs: { Cost }): number
   local sum = 0
   for _, cost in costs do
      sum += cost.amount * (world.economy.buy[(cost.kind :: any) + 1] or 1)
   end
   return sum
end

-- Healing can be bought repeatedly. Compare the injuries it can actually
-- heal with the cost of replacing that share of the affected units.
local function healing_repays(
   option: ResearchOption,
   patients: OwnRows,
   price_at_market: number
): boolean
   local replacement: { [number]: number } = {}
   for _, target in option.targets do
      local fact = world.fact_of(target)
      if fact then
         replacement[fact.index] = market_value(fact.base_costs)
      end
   end
   local recovered = 0
   for i = 1, patients.count do
      local worth = replacement[patients:definition(i)]
      if not worth then
         continue
      end
      local maximum, hp = patients:maximum_health(i), patients:health(i)
      if hp > 0 and maximum > hp then
         recovered += worth * math.min(1 - hp / maximum, option.value / 100)
         if recovered >= price_at_market then
            return true
         end
      end
   end
   return false
end

local function of(costs: { Cost }, kind: C3ResourceKind): number
   for _, cost in costs do
      if cost.kind == kind then
         return cost.amount
      end
   end
   return 0
end

-- gain: what the upgrade adds to the army's strength for what it costs
-- at the market's rates: the upgrades of what the army is made of come
-- first, the dearest of the few last.
type Offer = {
   option: ResearchOption,
   host: number,
   before_building: boolean,
   worth: number,
   cost: number,
   heads: number,
   gain: number,
}
-- The offers of the last look, in order, and the buildings it started a
-- research in.
local offers: { Offer } = {}
local busy: { [number]: boolean } = {}
local deepened_at: number?

function research.save(): number?
   return deepened_at
end

function research.load(at: number?)
   deepened_at = if at and math.abs(at) < math.huge then at else nil
end

-- A mine that repays the investment gets first use of surplus materials.
-- The budget already keeps the established production lines running.
local function deepen()
   if deepened_at and world.seconds - deepened_at < MINE_STAFF_SECONDS then
      return
   end
   for _, offer in offers do
      if offer.worth > MINE_INVESTMENT then
         break
      end
      if offer.worth ~= MINE_INVESTMENT or busy[offer.host] then
         continue
      end
      local option = offer.option
      local gold, food = of(option.costs, Resource.Gold), of(option.costs, Resource.Food)
      if (plan.budget[Resource.Food] or 0) - food < FIGHT_FOOD then
         continue
      end
      local floor = opening.plan.mercenary_gold
      if
         option.access == Enums.EconomyBlockReason.None
         and plan.affords(option.costs)
         and (plan.budget[Resource.Gold] or 0) - gold >= floor
      then
         plan.take(option.costs)
         busy[offer.host] = true
         deepened_at = world.seconds
         c3.command.research { host_id = offer.host, research = option.research }
         c3.report("research", { research = option.research or "", cost = offer.cost })
         return
      end
      if market.fund_gold(option.costs, 1, floor, option.research) then
         plan.take(option.costs)
         return
      end
   end
end

-- A full mine can earn back the next investment through a later level of
-- its own capacity chain. Charge each intervening level and the time to
-- complete it and staff the new places before another crew can join.
local function chain_return(
   options: { ResearchOption },
   first: ResearchOption,
   income: number
): number
   local levels_by_number: { [number]: ResearchOption } = {}
   for _, option in options do
      if
         option.effect == Effect.MineCapacity
         and option.branch == first.branch
         and option.level >= first.level
      then
         levels_by_number[option.level] = option
      end
   end
   local level, seconds, cost, earned, best = first.level, 0, 0, 0, 0
   local available = #world.peasants
   while levels_by_number[level] do
      local next_level = levels_by_number[level]
      if next_level.value <= 0 or next_level.value > available then
         break
      end
      seconds += next_level.seconds
      if seconds >= MINE_PAYBACK_SECONDS then
         break
      end
      cost += market_value(next_level.costs)
      earned += income * next_level.value * (MINE_PAYBACK_SECONDS - seconds)
      best = math.max(best, earned / math.max(1, cost))
      available -= next_level.value
      seconds += MINE_STAFF_SECONDS
      level += 1
   end
   return best
end

-- Starts what the budget pays of the offers of a pass, in order, one a
-- building, and keeps the price of the first it cannot pay.
local function start(first: boolean)
   local slot = if first then 1 else 2
   waiting[slot] = nil
   if first then
      advance_gold, drill_gold = 0, 0
   else
      research.gold = advance_gold
   end
   for _, offer in offers do
      if
         offer.worth ~= MINE_INVESTMENT
         and offer.before_building == first
         and not busy[offer.host]
      then
         local iron = of(offer.option.costs, Enums.ResourceKind.Iron)
         local gold = of(offer.option.costs, Resource.Gold)
         if
            offer.worth >= ACADEMY_SPARE
            and (
               offer.option.access ~= Enums.EconomyBlockReason.None
               or not plan.affords(offer.option.costs)
               or (plan.budget[Resource.Gold] or 0) - gold < opening.plan.mercenary_gold
               or (plan.budget[Resource.Food] or 0) - of(offer.option.costs, Resource.Food)
                  < FIGHT_FOOD
            )
         then
            continue
         end
         local technology = offer.worth == ADVANCE or offer.worth == LAND_SURVEY
         if technology and offer.option.access == Enums.EconomyBlockReason.None then
            plan.draw_capital(offer.option.costs)
         end
         local kept = offer.worth == FIGHT
            and (
               (plan.budget[Resource.Food] or 0) - of(offer.option.costs, Resource.Food)
                  < FIGHT_FOOD
               or iron > 0 and (plan.budget[Resource.Iron] or 0) - iron < FIGHT_IRON
            )
         if
            kept
            or not plan.affords(offer.option.costs)
            or offer.option.access ~= Enums.EconomyBlockReason.None
         then
            if
               offer.worth == FIGHT
               and of(offer.option.costs, Enums.ResourceKind.Gold) > GOLD_A_HEAD * offer.heads
            then
               continue
            end
            -- The first that waits for its price keeps it, and its
            -- building for itself. The ones after it are started from
            -- what that leaves, in the other buildings: the best upgrade
            -- of the foot waiting for its food does not keep the horse's
            -- cheap ones from the stable.
            if waiting[slot] == nil then
               plan.lack(offer.option.costs, 1, offer.option.research)
               if first and offer.worth == FIGHT and not kept then
                  drill_gold = gold
               end
               if technology then
                  advance_gold = gold
                  market.fund_gold(
                     offer.option.costs,
                     1,
                     opening.plan.mercenary_gold,
                     offer.option.research
                  )
               end
               plan.take(offer.option.costs)
               waiting[slot] = offer.option
               busy[offer.host] = true
               if not first then
                  research.gold = math.max(research.gold, gold)
               end
            end
            continue
         end
         plan.take(offer.option.costs)
         busy[offer.host] = true
         c3.command.research { host_id = offer.host, research = offer.option.research }
         c3.report("research", { research = offer.option.research or "", cost = offer.cost })
      end
   end
end

-- Fence off a reachable age payment before discretionary recruitment.
-- Workers, upkeep, emergency defence and ships keep their first claim.
-- Requote the menu so a lost prerequisite releases the reserve at once.
local research_fund: { [C3ResourceKind]: number } = {}
function research.budget()
   table.clear(research_fund)
   if world.economy.famine then
      return
   end
   -- A counted hire spends its gold immediately. Protect the next
   -- affordable drill between menu reviews, before those hires are queued.
   local advancing = age.wanted()
   if drill_gold > 0 and not advancing then
      local kept = math.min(drill_gold, math.max(0, plan.budget[Resource.Gold] or 0))
      research_fund[Resource.Gold] = kept
      plan.budget[Resource.Gold] -= kept
      return
   end
   if not advancing or picture.intruding > 0 then
      return
   end
   for _, center in world.standing(world.ROLE.center) do
      local menu = c3.own.menu(center.id)
      for _, option in (if menu then menu.research else {}) :: { ResearchOption } do
         if not age.advance(option) or option.running then
            continue
         end
         if
            option.access ~= Enums.EconomyBlockReason.None
            and option.access ~= Enums.EconomyBlockReason.InsufficientResources
         then
            continue
         end
         if world.economy.peace then
            market.fund_advance(option.costs)
         end
         for _, cost in option.costs do
            local cash = math.max(0, plan.budget[cost.kind] or 0)
            local gap = cost.amount - cash
            local due = if gap <= treasury.forecast(cost.kind, 90)
               then cost.amount
               else cost.amount * 0.5
            local kept = math.min(cash, due)
            research_fund[cost.kind] = kept
            plan.budget[cost.kind] -= kept
         end
         return
      end
   end
end

-- A think has two passes: the harvest before the town is built, as it
-- costs little and pays every minute after, and the rest after it, from
-- what the town's next buildings leave: drill that outbids a stable every
-- think leaves the town without its horse for a quarter of an hour.
function research.think(first: boolean)
   if not first then
      local kept = waiting[2]
      if looking then
         start(false)
      elseif kept then
         plan.lack(kept.costs, 1, kept.research)
         plan.take(kept.costs)
      end
      return
   end
   for kind, kept in research_fund do
      plan.budget[kind] += kept
   end
   table.clear(research_fund)
   local team_revealed = world.revealed
   looking = team_revealed ~= revealed
      or world.seconds - looked
         >= personality.interval("research", levels.research_seconds, looked)
   revealed = team_revealed
   if not looking then
      -- Between looks the research that waits for its price still keeps
      -- it: a price kept one think in three is sold off by the market in
      -- the other two.
      local kept = waiting[1]
      if kept then
         plan.lack(kept.costs, 1, kept.research)
         plan.take(kept.costs)
      end
      deepen()
      return
   end
   looked = world.seconds
   table.clear(offers)
   table.clear(busy)
   -- A kind is fielded from so many of it: an upgrade for a handful of
   -- officers is gold the foot does not get.
   local count: { [string]: number } = {}
   local fielded: { [string]: boolean } = {}
   for _, soldier in world.soldiers do
      local kind = soldier.definition or ""
      count[kind] = (count[kind] or 0) + 1
      if count[kind] >= FIELDED then
         fielded[kind] = true
      end
   end
   for _, gun in world.guns do
      local kind = gun.definition or ""
      count[kind] = (count[kind] or 0) + GUN_HEADS
      fielded[kind] = true
   end
   -- Naval guns and hulls under construction benefit from the same academy
   -- upgrades as a gun already in the field.
   if opening.apart then
      local ships = c3.own.objects { class = Enums.BotObjectClass.Warship }
      for i = 1, ships.count do
         local kind = world.name(ships:definition(i))
         count[kind] = (count[kind] or 0) + GUN_HEADS
         fielded[kind] = true
      end
   end
   -- The strength of each kind in the field, as the fights weigh it.
   local force: { [string]: number } = {}
   for kind, heads in count do
      force[kind] = heads * math.max(1, intel.force_of(world.fact_of(kind)))
   end
   local buy = world.economy.buy
   local trained: { [string]: boolean } = {}
   for _, product in world.endless do
      trained[product] = true
   end
   if opening.apart then
      for _, port in world.standing(world.ROLE.port) do
         local queue = world.ordered[port.id]
         if queue then
            for product in queue do
               trained[product] = true
            end
         end
      end
   end
   -- Prefer a drill which will affect the next clash. The truce gives a
   -- firm lower bound. After it, use the approach of visible formations.
   local contact = if picture.intruding > 0 then 20 else 120
   for _, group in sight.groups do
      if not group.visible then
         continue
      end
      local d = world.distance(group, world.home)
      local closing = ((world.home.x - group.x) * group.vx + (world.home.z - group.z) * group.vz)
         / math.max(d, 1)
      if closing > 0 then
         contact = math.min(contact, math.max(20, (d - 40) / closing))
      end
   end
   contact = math.max(contact, opening.peace_minutes * 60 - world.seconds)
   local wood = workers.wood + workers.stone > 0
   local shipyards = opening.apart and world.built(world.ROLE.port) >= 2
   local deep_mine_minute = levels.deep_mine_minute
   local invest_in_mines = deep_mine_minute ~= nil and world.minutes >= deep_mine_minute
   local deepening = false
   local patients: OwnRows?
   local advancing = age.wanted()
   local hiring = opening.name == "five-thousand" and world.built(world.ROLE.diplomacy) > 0
   local before_stable = world.built(world.ROLE.stable) == 0
      and opening.peace_minutes * 60 - world.seconds <= 120

   -- Every research a building can start now, once: two barracks offer the
   -- same one.
   local listed: { [string]: boolean } = {}
   for _, list in world.buildings do
      for _, building in list do
         if not barren[building.definition] then
            local menu = c3.own.menu(building.id)
            local options: { ResearchOption } = if menu then menu.research else {}
            if #options == 0 then
               barren[building.definition] = true
            end
            local pit = building.mine
            local definition = if invest_in_mines
                  and pit
                  and pit.occupants >= pit.capacity
               then c3.data.definitions[building.definition]
               else nil
            local mine = definition and definition.object.mine
            local invest = mine
                  and (mine.resource == Resource.Gold or shipyards and workers.digs(mine.resource))
                  and picture.home(building)
                  and world.safe(building, intel.near(building, MINE_SAFE_REACH), building.id)
               or false
            for _, option in options do
               if revealed and option.effect == Effect.Balloon then
                  -- The team already has the benefit. Free the academy and recover the cost.
                  if option.running then
                     c3.command.research {
                        host_id = building.id,
                        research = option.research,
                        cancel = true,
                     }
                  end
                  continue
               end
               local worth = WORTH[option.effect]
               if age.advance(option) then
                  if not advancing then
                     continue
                  end
                  worth = ADVANCE
               elseif advancing and worth == SURVEY then
                  worth = LAND_SURVEY
               end
               local id = option.research or ""
               local wanted = worth ~= nil
               local heads, strength, mine_return = 0, 0, 0
               local value = market_value(option.costs)
               local host = world.fact(building)
               if worth == MINE then
                  if option.level > levels.mine_level then
                     continue
                  end
                  local gold = host ~= nil
                     and host.mine_resource == Enums.ResourceKind.Gold
                     and world.minutes >= GOLD_MINUTE
                  local deep = if gold then MINE_LEVEL + 1 else MINE_LEVEL
                  -- A new mine on a free deposit comes before a deeper one.
                  wanted = option.level <= deep and world.minutes >= MINE_MINUTE and build.open == 0
                  if invest and mine and option.value > 0 then
                     local earned = option.value
                        * mine.output
                        * MINE_OUTPUT_RATE
                        * math.max(0, MINE_PAYBACK_SECONDS - option.seconds)
                     local ore_price = buy[(mine.resource :: any) + 1] or 1
                     local returns = earned * ore_price / math.max(1, value)
                     if
                        shipyards
                        and returns < 1
                        and (
                           option.access == Enums.EconomyBlockReason.None
                           or option.access == Enums.EconomyBlockReason.InsufficientResources
                        )
                     then
                        returns =
                           chain_return(options, option, mine.output * MINE_OUTPUT_RATE * ore_price)
                     end
                     if returns >= 1 then
                        -- A routine level can still use the normal research budget
                        -- while the crew of a deeper investment is filling its mine.
                        if not wanted then
                           worth = MINE_INVESTMENT
                        end
                        wanted = true
                        heads, mine_return = if pit then pit.occupants else 0, returns * value
                     end
                  end
                  if invest and option.running then
                     deepening = true
                  end
                  id = id .. "@" .. building.id
               elseif worth == SURVEY then
                  wanted = opening.apart and world.built(world.ROLE.port) > 0 and workers.spare
               elseif worth == WOOD then
                  wanted = wood
               elseif worth == FIGHT then
                  wanted = false
                  -- What trains a kind faster or cheaper is worth the kind
                  -- a line trains without end, not the few guns a depot
                  -- casts.
                  local line = option.effect == Effect.BuildTimePercent
                     or option.effect == Effect.PricePercent
                  for _, target in option.targets do
                     if not line or trained[target] then
                        wanted = wanted or fielded[target] == true
                        heads += count[target] or 0
                        strength += force[target] or 0
                        local fact = if trained[target] then world.fact_of(target) else nil
                        if fact and fact.build_seconds > 0 then
                           strength += math.min(12, contact / fact.build_seconds) * intel.force_of(
                              fact
                           )
                        end
                     end
                  end
                  if option.seconds > contact then
                     strength *= contact / option.seconds
                  end
                  wanted = wanted and world.minutes >= FIGHT_MINUTE
               end
               if
                  shipyards
                  and workers.spare
                  and not wanted
                  and host ~= nil
                  and host.ai_role == world.ROLE.academy
                  and option.access == Enums.EconomyBlockReason.None
               then
                  -- Complete an affordable academy project from what the active
                  -- lines and mines left; optional projects never reserve funds.
                  if option.effect == Effect.Healing then
                     local rows: OwnRows = patients or c3.own.objects()
                     patients = rows
                     worth, wanted = HEAL, healing_repays(option, rows, value)
                  else
                     worth, wanted = ACADEMY_SPARE, true
                  end
               end
               local share = if PERCENT[option.effect]
                  then math.clamp(math.abs(option.value) / 100, LEAST_GAIN, MOST_GAIN)
                  else LEVEL_GAIN
               local open = option.access == Enums.EconomyBlockReason.None
                  or option.access == Enums.EconomyBlockReason.InsufficientResources
               if worth and wanted and open and not option.running and not listed[id] then
                  listed[id] = true
                  -- A staffed island gold mine can use the next ordinary level
                  -- as soon as it finishes. Fund it before committing to a new yard.
                  local full_gold = opening.apart
                     and worth == MINE
                     and pit ~= nil
                     and pit.occupants >= pit.capacity
                     and host ~= nil
                     and host.mine_resource == Resource.Gold
                  -- Hired riders can already raid while the stable is being
                  -- funded. Spend on their infantry screen first if a drill
                  -- can still land in time for contact.
                  local drill = false
                  if
                     before_stable
                     and worth == FIGHT
                     and host ~= nil
                     and host.ai_role == world.ROLE.barracks
                     and heads >= 3 * FIELDED
                     and option.seconds <= contact
                  then
                     local screen = hiring
                        and option.level <= 3
                        and of(option.costs, Resource.Gold) <= GOLD_A_HEAD * heads
                        and (plan.budget[Resource.Food] or 0)
                           >= of(option.costs, Resource.Food) + FIGHT_FOOD
                     drill = screen
                        or (
                           opening.doctrine == "mounted_disruption"
                           and opening.mercenaries
                           and levels.mercenaries > 0
                           and option.access == Enums.EconomyBlockReason.None
                           and plan.affords(option.costs)
                        )
                  end
                  -- Keep the first mill upgrade. Academy improvements can use
                  -- what remains after the diplomatic centre has its timber.
                  local wait_for_hiring = opening.name == "five-thousand"
                     and opening.mercenaries
                     and levels.mercenaries > 0
                     and host ~= nil
                     and host.ai_role == world.ROLE.academy
                     and world.count(world.ROLE.diplomacy) == 0
                  offers[#offers + 1] = {
                     option = option,
                     host = building.id,
                     before_building = (worth == HARVEST and not wait_for_hiring)
                        or worth == ADVANCE
                        or worth == LAND_SURVEY
                        or full_gold
                        or drill,
                     worth = worth,
                     cost = price(option.costs),
                     heads = heads,
                     gain = (mine_return + strength * share) / math.max(1, value),
                  }
               end
            end
         end
      end
   end
   if deepening then
      for index = #offers, 1, -1 do
         if offers[index].worth == MINE_INVESTMENT then
            table.remove(offers, index)
         end
      end
   end
   table.sort(offers, function(a: Offer, b: Offer): boolean
      if a.worth ~= b.worth then
         return a.worth < b.worth
      end
      if
         (a.worth == FIGHT or a.worth == MINE_INVESTMENT or a.worth == MINE) and a.gain ~= b.gain
      then
         return a.gain > b.gain
      end
      if a.worth == MINE_INVESTMENT and a.heads ~= b.heads then
         return a.heads > b.heads
      end
      return a.cost < b.cost
   end)
   start(true)
   deepen()
end

return research
