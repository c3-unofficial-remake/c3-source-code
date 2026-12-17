--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Production lines: what the centres and barracks train. An army grows as
-- fast as its lines run, so every line is kept busy before anything else
-- is paid for. A town centre, a barracks and a stable train on an endless
-- order: the engine pays for each unit as it starts and waits when the
-- stock is short, so a line never stands idle between two thinks and
-- nothing is paid ahead. What is hired, guns and what is wanted by the
-- piece (a raid's horse, an officer and his drummer) stay counted orders:
-- an endless order steps behind a counted one after each unit, so the pair
-- is trained between two soldiers and the line goes on.
local Enums = require "@lib/enums"
local world = require "@pkg/world"
local plan = require "@pkg/plan"
local levels = require "@pkg/levels"
local opening = require "@pkg/opening"
local sea = require "@pkg/naval/sea"
local ships = require "@pkg/naval/ships"
local research = require "@pkg/economy/research"
local build = require "@pkg/economy/build"
local strategy = require "@pkg/war/strategy"
local squads = require "@pkg/war/squads"
local siege = require "@pkg/war/siege"
local intel = require "@pkg/war/intel"
local counters = require "@pkg/economy/counters"
local switch = require "@pkg/switch"

local lines = {}

-- The workforce the bot aims at by the minute, how many peasants short of
-- it the centres go back to training, and what a host keeps queued of a
-- counted order.
local WORKFORCE_START = 20
local WORKFORCE_A_MINUTE = 14
local PEASANTS_SHORT = 3
-- The iron in stock under which the barracks trains musketeers, and over
-- which it goes back to pikemen.
local IRON_SHORT = 100
local IRON_AGAIN = 400
local shot = false
-- The food in stock under which the lines train on counted orders, and
-- over which they go back to the endless ones: an endless order waits
-- under the engine's reserve, which a low start is under from its first
-- minute, and a counted one trains to the last hundred.
local COUNTED_FOOD = 1500
local ENDLESS_AGAIN = 2500
local counted = false
local QUEUED = 4
-- The centres train peasants, and stop, for at least so long each.
local GROWING: switch.Timing = { least_on = 20, least_off = 20 }
local growing = switch.new(true)
-- The room under the housing and the match's limit that is the peasants':
-- with no more than this left, nothing but a peasant is trained. Soldiers
-- that fill the last room leave none for a peasant lost, and a town
-- without peasants starves its army. And under a limit the rules set, the
-- share of it that is the peasants' whatever the room: the soldiers stop
-- at the rest.
local PEASANT_ROOM = 15
local PEASANT_SHARE = 0.3
local crowded = false
-- Seconds a gun may take to appear after it is built, before the next is
-- ordered.
local GUN_SECONDS = 10

local gun_ordered = -math.huge
-- What the diplomatic centre hires, read once from its menu, and how many
-- of a mercenary the spare gold must pay before it is the one hired.
type Hired = { definition: string, worth: number, gold: number, horse: boolean }
local hired: { Hired }?
-- The horse the stables train, looked up again every so many seconds: a
-- research opens a better one.
local horse: string?
local horse_looked = -math.huge
local HORSE_SECONDS = 30
local HIRED_AHEAD = 10
-- The gold the town and the research left over at the last think: a
-- dearer mercenary is hired from that at once. From what they still wait
-- for it is hired only once the stock pays this many: an upgrade of the
-- harvest that waits behind dragoons costs the food of half a game, and
-- gold that lies for an upgrade minutes away is an army that is not
-- there.
local HIRED_BANKED = 30
local left = 0
-- How many times the cheap foot's force a second a dearer mercenary brings
-- before it is hired in its place.
local HIRED_WORTH = 1.5
-- Seconds between orders for an officer and a drummer.
local OFFICER_SECONDS = 30
local officer_ordered = -math.huge

-- When each host was last told its endless order, by its id, and the
-- seconds its queue is given to show the order before it is told again.
local asked: { [number]: number } = {}
local ASKED_SECONDS = 5
-- What the budget keeps for the endless orders before the town and the
-- research spend: the food under which the engine makes such an order
-- wait, and a unit a host. A counted order was paid ahead; an endless one
-- is paid a unit at a time, and a town that spends the stock to nothing
-- between two units stops every line at once.
local ENDLESS_FOOD = c3.engine.endless_food_reserve

local function recruit_cycles(fact: world.Fact?): number
   return if fact
      then 1 + math.ceil(world.turn_seconds * levels.stride / math.max(1, fact.build_seconds))
      else 0
end

-- Keeps every host of a role on an endless order of the product, a role
-- or a definition, and takes it off one when there is none or another:
-- the product changes with the plan. A unit a host starts this think is
-- taken from the budget, and one the stock cannot pay is lacked, so the
-- market buys toward it.
local function run(role: number, product: (number | string)?, only: world.Entity?)
   local definition = if type(product) == "string"
      then product
      elseif product then world.of_role[product]
      else nil
   local fact = world.fact_of(definition)
   if fact == nil then
      definition = nil
   end
   local hosts: { world.Entity } = if only then { only } else world.standing(role)
   for _, host in hosts do
      local had = world.endless[host.id]
      -- An endless queue draws from the real stock between thinks. Allow
      -- enough time for the fastest product to finish before the next
      -- decision, and cancel an existing queue as soon as it loses cover.
      local cycles = recruit_cycles(fact)
      -- A running line goes on while the budget pays one more item; a new
      -- one starts only once it pays the cycles to the next decision, so a
      -- budget near the line does not cancel and enqueue it think by think.
      local running = had ~= nil and had == definition
      local next_product = if fact
            and plan.affords(fact.base_costs, if running then 1 else cycles)
         then definition
         else nil
      if
         had ~= next_product
         and (not next_product or world.seconds - (asked[host.id] or -math.huge) >= ASKED_SECONDS)
      then
         if had then
            c3.command.production {
               host_id = host.id,
               kind = Enums.ProductionCommandKind.Cancel,
               product = had,
               amount = -1,
            }
         end
         if next_product then
            c3.command.production {
               host_id = host.id,
               kind = Enums.ProductionCommandKind.Enqueue,
               product = next_product,
               amount = -1,
            }
         end
         asked[host.id] = world.seconds
      end
      if fact then
         if not plan.affords(fact.base_costs, 1) then
            plan.lack(fact.base_costs, 1, definition :: string)
         end
         if next_product then
            plan.take(fact.base_costs, cycles)
         end
      end
   end
end

-- Keeps the product, a role or a definition, queued at every host of a role,
-- as far as the budget goes; returns what it queued.
local function train(
   role: number,
   product: number | string,
   wanted: number,
   only: world.Entity?
): number
   local definition = if type(product) == "string" then product else world.of_role[product]
   local fact = world.fact_of(definition)
   if not fact then
      return 0
   end
   local trained = 0
   local hosts: { world.Entity } = if only then { only } else world.standing(role)
   for _, host in hosts do
      local items = world.ordered[host.id]
      local queued = items and items[definition] or 0
      local amount = math.min(QUEUED - queued, wanted - trained)
      while amount > 0 and not plan.affords(fact.base_costs, amount) do
         amount -= 1
      end
      if amount <= 0 and queued < QUEUED and trained < wanted then
         plan.lack(fact.base_costs, 1, definition)
      end
      if amount > 0 then
         c3.command.production {
            host_id = host.id,
            kind = Enums.ProductionCommandKind.Enqueue,
            product = definition,
            amount = amount,
         }
         plan.take(fact.base_costs, amount)
         trained += amount
      end
   end
   return trained
end

-- Peasants at the centres while the workforce is under its goal: the
-- order comes off at the goal and goes back on once so many are short, so
-- a level that grows slower than its centres train does not stop a
-- peasant half made every think.
-- A line trains on an endless order, or on counted ones while food is
-- short.
local function line(role: number, product: (number | string)?, only: world.Entity?)
   if crowded and role ~= world.ROLE.center then
      product = nil
   end
   if counted and product ~= nil then
      run(role, nil, only)
      train(role, product, if only then 1 else #world.standing(role), only)
   else
      run(role, product, only)
   end
end

-- Plan a short run of each host in turn. Projecting the previous hosts'
-- output into the field count avoids switching every barracks to the same
-- missing arm. A change of iron supply can interrupt the run.
type Run = { product: string, until_at: number, scarce: boolean }
local runs: { [number]: Run } = {}
local RUN_SECONDS = 45

local function foot(role: number, line_role: number, shot_role: number, scarce: boolean)
   local hosts = world.standing(role)
   if #hosts == 0 then
      return
   end
   local target = counters.mix().pike
   local balance = 0
   local counted_types: { [string]: number } = {}
   local function include(name: string?, share: number)
      if not name or counted_types[name] then
         return
      end
      local own = c3.own.count(name)
      counted_types[name] = own.completed
      balance += share * (own.completed + own.queued)
   end
   for _, host in hosts do
      local run = runs[host.id]
      if not run or run.until_at <= world.seconds or run.scarce ~= scarce then
         local menu = c3.own.menu(host.id)
         local pike, musket = nil :: string?, nil :: string?
         for _, entry in (if menu then menu.options else {}) :: { ObjectOption } do
            if
               not entry.definition
               or (
                  entry.access ~= Enums.EconomyBlockReason.None
                  and entry.access ~= Enums.EconomyBlockReason.InsufficientResources
               )
            then
               continue
            end
            local kind = world.role_of(entry.definition)
            if kind == line_role then
               pike = entry.definition
            end
            if kind == shot_role then
               musket = entry.definition
            end
         end
         include(pike, 1 - target)
         include(musket, -target)
         -- Posts and the guard take the first recruits. Splitting that
         -- intake between troop types strands two half-squads at muster.
         local forming = role == world.ROLE.barracks
            and pike ~= nil
            and squads.formable[pike]
            and (counted_types[pike] or 0) < squads.first_cohort
            and world.minutes < math.max(10, opening.peace_minutes)
         local product = if musket and (scarce or not pike or (not forming and balance > 0))
            then musket
            else pike
         if not product then
            runs[host.id] = nil
            line(role, nil, host)
            continue
         end
         local selection: Run = {
            product = product,
            until_at = world.seconds + RUN_SECONDS + host.id % 11,
            scarce = scarce,
         }
         runs[host.id], run = selection, selection
      end
      local fact = world.fact_of(run.product)
      local share = if world.role_of(run.product) == line_role then 1 - target else -target
      include(run.product, share)
      if fact then
         balance += share * RUN_SECONDS / math.max(1, fact.build_seconds)
      end
      line(role, run.product, host)
   end
end

-- Whether the town trains peasants it is short of.
function lines.short(): boolean
   return growing.on
end

function lines.peasants()
   local food = world.stock[Enums.ResourceKind.Food] or 0
   if food < COUNTED_FOOD then
      counted = true
   elseif food >= ENDLESS_AGAIN then
      counted = false
   end
   if not counted then
      plan.take { { kind = Enums.ResourceKind.Food, amount = ENDLESS_FOOD } }
   end
   local housed = world.built(world.ROLE.center) > 0 and world.economy.housing > 0
   local room = math.min(if housed then world.economy.housing else math.huge, opening.limit)
      - world.economy.population
   local working = #world.peasants + world.miners
   local workforce = levels.peasants
   if levels.late_share > 0 and room > PEASANT_ROOM and build.mature_economy() then
      local own, threat = intel.forces(world.home, 60)
      if own >= threat then
         -- A secure town can keep opening fields and deposits even when
         -- its army just took losses. Leave the army its share of the limit.
         workforce = math.max(workforce, opening.limit * levels.late_share)
      end
   end
   local goal =
      math.min(workforce, WORKFORCE_START + WORKFORCE_A_MINUTE * levels.workforce * world.minutes)
   local short = math.ceil(goal) - working
   switch.step(growing, short >= PEASANTS_SHORT, short <= 0, GROWING)
   local most = opening.limit - math.min(levels.peasants, opening.limit * PEASANT_SHARE)
   crowded = room <= PEASANT_ROOM or world.economy.population - working >= most
   if room > PEASANT_ROOM then
      world.full_since = nil
   elseif world.full_since == nil then
      world.full_since = world.seconds
   end
   local center, peasant = world.ROLE.center, world.ROLE.peasant
   local definition = world.of_role[peasant]
   local fact = world.fact_of(definition)
   local centers = world.standing(center)
   local queued = 0
   if definition then
      for _, host in centers do
         local orders = world.ordered[host.id]
         if orders then
            queued += orders[definition] or 0
         end
      end
   end
   local cycles = recruit_cycles(fact)
   local missing = short - queued
   -- Close to the target, order only the workers still missing after the
   -- paid queue. Several endless queues could finish before the next think.
   if not growing.on or counted or missing <= #centers * cycles then
      run(center, nil)
      if growing.on and missing > 0 then
         train(center, peasant, math.min(missing, #centers))
      end
   else
      run(center, peasant)
   end
end

-- Keep the early screen together before filling the counter mix. On a
-- low start musketeers can keep a line running while the smith and town
-- have left too little iron for pikemen.
function lines.troops()
   local ROLE = world.ROLE
   local iron = world.stock[Enums.ResourceKind.Iron] or 0
   if iron < IRON_SHORT then
      shot = true
   elseif iron >= IRON_AGAIN then
      shot = false
   end
   foot(ROLE.barracks18, ROLE.pikeman18, ROLE.musketeer18, shot)
   foot(ROLE.barracks, ROLE.pikeman, ROLE.musketeer, opening.low and shot)
end

-- Mercenaries at the diplomatic centre: hired while more gold is left than
-- the starting plan's reserve, the cheap foot by default: nothing else
-- brings as much force for its gold and its pay. The centre hires one at a
-- time, so once the gold piles up its seconds are what is scarce: then it
-- hires the mercenary that brings clearly more force a second, when the
-- spare gold pays for a while of it. Gold left lying for a barracks that
-- costs twenty-five times the first is an army that is not there.
local function offered(): { Hired }
   local known = hired
   if known then
      return known
   end
   local host = world.standing(world.ROLE.diplomacy)[1]
   local menu = host and c3.own.menu(host.id)
   if menu == nil then
      return {}
   end
   local found: { Hired } = {}
   hired = found
   for _, entry in menu.options do
      world.learn(entry and entry.definition)
   end
   for _, entry in menu.options do
      local fact = entry and world.fact_of(entry.definition)
      local cost = fact and fact.base_costs[1]
      if
         entry
         and entry.definition
         and fact
         and fact.mercenary
         and fact.armed
         and cost
         and fact.build_seconds > 0
      then
         table.insert(found, {
            definition = entry.definition,
            worth = math.max(1, fact.ai_force) / fact.build_seconds,
            gold = cost.amount,
            horse = fact.usage == Enums.ObjectUsage.FastHorse,
         })
      end
   end
   return found
end

function lines.settle()
   left = plan.budget[Enums.ResourceKind.Gold] or 0
   for id in runs do
      if not world.by_id[id] then
         runs[id] = nil
      end
   end
   for id in asked do
      if not world.by_id[id] then
         asked[id] = nil
      end
   end
end

function lines.mercenaries()
   if crowded then
      return
   end
   local spare = (plan.budget[Enums.ResourceKind.Gold] or 0) - opening.plan.mercenary_gold
   if levels.mercenaries == 0 or spare <= 0 then
      return
   end
   -- The cheap foot is hired before anything: the centre hires one at a
   -- time, so it takes a trickle of gold, and for that gold nothing brings
   -- as much. A dearer mercenary leaves the research that waits its gold
   -- (economy/research.luau): it is what emptied the stock.
   spare -= research.gold
   local free = math.min(spare, left - opening.plan.mercenary_gold)
   local cheap = world.fact_of(world.of_role[world.ROLE.mercenary])
   local best: string?, most =
      nil,
      HIRED_WORTH * (if cheap and cheap.build_seconds > 0
         then math.max(1, cheap.ai_force) / cheap.build_seconds
         else 0)
   for _, one in offered() do
      if
         not one.horse
         and (one.gold * HIRED_AHEAD <= free or one.gold * HIRED_BANKED <= spare)
         and one.worth > most
      then
         best, most = one.definition, one.worth
      end
   end
   train(world.ROLE.diplomacy, best or world.ROLE.mercenary, levels.mercenaries)
end

-- The fast horse the riders are short of (war/strategy.luau), hired before the
-- foot: a troop that rides in the first minutes finds peasants unguarded.
function lines.raiders()
   if crowded then
      return
   end
   if strategy.short <= 0 then
      return
   end
   for _, one in offered() do
      if one.horse then
         train(world.ROLE.diplomacy, one.definition, math.min(strategy.short, QUEUED))
         return
      end
   end
end

-- Horse at the stables: of what a stable trains now, the horse that brings
-- the most strength a second, as the fights measure it (war/intel.luau),
-- for no pay in gold: where a stable trains dragoons, they are worth
-- several reiters each and are paid in food. A horse reaches the army in
-- half a foot soldier's time.
function lines.cavalry()
   local stables = world.standing(world.ROLE.stable)
   if #stables == 0 then
      return
   end
   if world.seconds - horse_looked >= HORSE_SECONDS then
      horse_looked = world.seconds
      local menu = c3.own.menu(stables[1].id)
      local best: string?, most = nil, 0
      if menu then
         for _, entry in menu.options do
            world.learn(entry and entry.definition)
         end
         for _, entry in menu.options do
            local fact = entry and world.fact_of(entry.definition)
            local open = entry
               and (
                  entry.access == Enums.EconomyBlockReason.None
                  or entry.access == Enums.EconomyBlockReason.InsufficientResources
               )
            local paid = false
            local upkeep: { Cost } = if fact then fact.upkeep else {}
            for _, cost in upkeep do
               paid = paid or cost.kind == Enums.ResourceKind.Gold
            end
            if
               entry
               and entry.definition
               and fact
               and open
               and fact.armed
               and not paid
               and fact.build_seconds > 0
            then
               local worth = intel.force_of(fact) / fact.build_seconds
               if fact.attack_range < 8 then
                  worth *= 1 + counters.mix().cavalry
               end
               if worth > most then
                  best, most = entry.definition, worth
               end
            end
         end
      end
      horse = best
   end
   line(world.ROLE.stable, horse)
end

-- A new squad needs one of each required role. A surviving drummer or
-- an officer already training can serve the next squad.
function lines.officers()
   if crowded or world.seconds - officer_ordered < OFFICER_SECONDS then
      return
   end
   if not squads.needs_officer and not squads.needs_drummer then
      return
   end
   local officer = world.of_role[world.ROLE.officer]
   local recruitment = world.recruitment(officer)
   if not officer or not recruitment then
      return
   end
   if squads.needs_officer and c3.own.count(officer).queued == 0 then
      if train(world.ROLE.barracks, officer, 1) == 0 then
         return
      end
      officer_ordered = world.seconds
   end
   local drummer = recruitment.drummer
   if squads.needs_drummer and drummer and c3.own.count(drummer).queued == 0 then
      if train(world.ROLE.barracks, drummer, 1) > 0 then
         officer_ordered = world.seconds
      end
   end
end

-- A gun fighting on the receiving island cannot serve the home army.
local function deployed_guns(): number
   local across = 0
   if sea.cut then
      for _, gun in world.guns do
         local land = world.landmass(gun)
         if land > 0 and land ~= sea.landmass then
            across += 1
         end
      end
   end
   return math.min(across, levels.guns)
end

-- Where resources are millions, the army keeps so many times the level's guns.
local RICH_GUNS = 3

-- Returns whether the expedition needs another depot to field its guns.
function lines.guns(): boolean
   if crowded then
      return false
   end
   local cannon = world.of_role[world.ROLE.cannon]
   local fact = world.fact_of(cannon)
   local depot = world.standing(world.ROLE.depot)[1]
   if not fact or not depot or world.seconds - gun_ordered < fact.build_seconds + GUN_SECONDS then
      return false
   end
   local rich = opening.name == "millions"
   -- Where resources are millions a town falls to guns (war/siege): half
   -- of them mortars, which outrange its fire further still.
   local most = if rich then levels.guns * RICH_GUNS else levels.guns
   local battery = if siege.needs_guns then 0.5 else counters.mix().guns
   most += math.round(levels.guns * battery)
   local deployed = deployed_guns()
   if deployed > 0 then
      -- Count guns aboard the relief ferries as well as those on land.
      local guns = c3.own.objects { class = Enums.BotObjectClass.Artillery }
      if guns.count >= most + deployed then
         return false
      end
      local menu = c3.own.menu(depot.id)
      if menu then
         for _, entry in menu.options do
            if
               entry.definition == cannon
               and entry.access == Enums.EconomyBlockReason.ArtilleryLimit
            then
               return #world.unfinished(world.ROLE.depot) == 0
                  and world.built(world.ROLE.port) >= ships.port_target()
            end
         end
      end
   elseif #world.guns >= most then
      return false
   end
   local piece = world.ROLE.cannon
   local mortar = world.of_role[world.ROLE.mortar]
   if (rich or battery >= 0.25) and mortar and c3.own.count(mortar).completed * 2 < #world.guns then
      piece = world.ROLE.mortar
   end
   if train(world.ROLE.depot, piece, 1) > 0 then
      gun_ordered = world.seconds
   end
   return false
end

return lines
