--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The ports and what they build: the port the town raises by the sea
-- (economy/build.luau asks here), the warships and the ferries the ports
-- train, and what a ship is worth in a fight, from the gameplay data.
-- Ships are paid from the think's budget after the land lines; what a
-- ship the bot needs lacks is lacked, so the market buys its wood.
local Enums = require "@lib/enums"
local Class = Enums.BotObjectClass
local world = require "@pkg/world"
type Point = world.Point
local plan = require "@pkg/plan"
local levels = require "@pkg/levels"
local sea = require "@pkg/naval/sea"
local ports = require "@pkg/naval/ports"
local intel = require "@pkg/war/intel"

-- What a fight needs of a ship's definition: its hit points, its fire (its
-- weapons' damage a second, as the danger fields count it), its longest
-- reach and the units it carries.
export type Hull = {
   hit_points: number,
   fire: number,
   reach: number,
   capacity: number,
   armed: boolean,
   fishing: boolean,
}

local ships = {
   -- Whether the fleet's make-up wants heavy ships now: their research is
   -- sought then.
   heavy_wanted = false,
   -- Whether the fleet leads the enemy's at sea:
   -- ferries past the first few are built only then, since a ferry sails and
   -- waits where only a leading fleet keeps it afloat.
   lead = false,
   -- The fleet's power that clears the enemy warships holding the sea
   -- while they outweigh it, 0 while the sea is not lost (naval/fleet sets
   -- it): the ports train warships first then.
   sea_wanted = 0,
}

-- The minute from which a port goes up where land leads to the enemy, and
-- where only the sea does; and the minute warships are trained from where
-- land leads.
local PORT_MINUTE = 10
local CUT_PORT_MINUTE = 3
local WARSHIP_MINUTE = 12
-- Ferries kept where an enemy is across the sea: at least so many, one
-- more for every so many soldiers, at most so many; the share of the
-- warships the level keeps that a map where land leads to every enemy
-- trains, and how many times its number a held crossing lets it train.
local FERRIES = 5
local SOLDIERS_A_FERRY = 150
local MOST_FERRIES = 14
-- The warships from which ferries are built before more of them.
local ESCORT_SHIPS = 3
local COAST_SHARE = 0.5
-- The ships queued at a port at once.
local QUEUED = 1
-- A town can support another slipway once its yards are occupied and
-- the army waiting for passage has outgrown their ferry capacity.
local PORT_LIMIT = 4
-- A second yard can supply the town while the other yards build the convoy.
-- Size its fishing fleet from the hands the land economy still needs on food.
local FOOD_HANDS_PER_BOAT = 4

local hulls: { [string]: Hull } = {}
local hullless: { [string]: boolean } = {}

function ships.hull(definition: string?): Hull?
   local name = definition or ""
   if hullless[name] then
      return nil
   end
   local known = hulls[name]
   if known then
      return known
   end
   local found = c3.data.definitions[name]
   if found == nil or found.object.medium ~= Enums.ObjectMedium.Water then
      hullless[name] = true
      return nil
   end
   local object = found.object
   local fire, reach = 0, 0
   for _, mount in object.combat.mounts do
      local weapon = mount.weapon and c3.data.weapons[mount.weapon]
      if
         weapon
         and mount.enabled
         and weapon.kind ~= Enums.WeaponKind.None
         and weapon.kind ~= Enums.WeaponKind.Heal
      then
         local projectile = weapon.projectile and c3.data.projectiles[weapon.projectile]
         local damage = math.max(weapon.damage, projectile and projectile.damage or 0)
         fire += damage / math.max(0.5, weapon.pause)
         reach = math.max(reach, weapon.maximum_range)
      end
   end
   local hull: Hull = {
      hit_points = object.health.hit_points,
      fire = fire,
      reach = reach,
      capacity = if object.transport then object.transport.capacity else 0,
      armed = fire > 0,
      fishing = object.fishing ~= nil,
   }
   hulls[name] = hull
   return hull
end

-- What a ship counts for in a fight: its fire and its hit points together.
function ships.power(hull: Hull?, health: number?): number
   if hull == nil or not hull.armed then
      return 0
   end
   return math.sqrt(hull.fire * (health or hull.hit_points))
end

-- The roles of the buildings the heavy ships' research waits for
-- (ships.research).
local needed_roles: { [number]: boolean } = {}

function ships.port_target(): number
   return if sea.cut
      then math.clamp(math.ceil(#world.soldiers / SOLDIERS_A_FERRY), 1, PORT_LIMIT)
      else 1
end

-- The buildings the sea wants now, once its minute has come: a port, and
-- the artillery depot every ship of the port needs.
function ships.wanted(): { number }
   local ROLE = world.ROLE
   if
      not sea.used()
      or world.minutes < (if sea.cut or sea.provisional then CUT_PORT_MINUTE else PORT_MINUTE)
   then
      return {}
   end
   local roles: { number } = {}
   local yards = world.standing(ROLE.port)
   local backup = not sea.provisional and not ports.has_backup(yards)
   if (backup or #yards < ships.port_target()) and #world.unfinished(ROLE.port) == 0 then
      local occupied = true
      for _, port in yards do
         if not next(world.ordered[port.id] or {}) then
            occupied = false
            break
         end
      end
      if backup or occupied then
         roles[#roles + 1] = ROLE.port
      end
   end
   if world.count(ROLE.depot) == 0 then
      roles[#roles + 1] = ROLE.depot
   end
   -- A building the heavy ships' research waits for: the century's
   -- research needs a church, which the town has no other use for.
   for role in needed_roles do
      if world.count(role) == 0 and not table.find(roles, role) then
         roles[#roles + 1] = role
      end
   end
   return roles
end

-- The fleet is made for what the enemy sails, by its census:
--   swarm  a fleet of many cheap ships: more of the cheap ships that bring
--          the most power for their price, up to twice the level's number,
--          with few heavy ones among them
--   heavy  heavy ships: half the fleet of the strongest ships the port
--          builds, for they outlast a cheap ship's fire
--   line   nothing to speak of: the cheap ships, and a heavy share once the
--          match is rich
-- A heavy ship is one that brings HEAVY_STEP times a cheap one's power, a
-- ship of the line or the fleet's 18th-century ships. They cost a fortune
-- and pay for themselves over a long match, so they are only ever a share
-- of the fleet, sailed with the cheap ones.
local RICH_MINUTE = 25
local RICH_FOOD = 50000
local HEAVY_STEP = 1.5
local SWARM_SHARE = 0.8
local SWARM_TIMES = 1.2
local HEAVY_SHARE = { swarm = 0.15, heavy = 0.5, line = 0.3 }
local DOCTRINE_SECONDS = 20
-- A make-up holds at least this long: what the team sees of the enemy's
-- fleet comes and goes with its sight, not with the enemy's ships.
local DOCTRINE_HOLD = 180

local function rich(): boolean
   return world.minutes >= RICH_MINUTE and (world.stock[Enums.ResourceKind.Food] or 0) >= RICH_FOOD
end

-- The enemy warships the team knows alive, and their power.
function ships.enemy_fleet(): (number, number)
   local count, power = 0, 0
   for _, enemy in intel.enemies do
      if enemy.alive then
         local census = c3.seen.census(enemy.slot)
         for index = 1, census.count do
            local hull = ships.hull(world.name(census:definition(index)))
            if hull and hull.armed and not hull.fishing and hull.capacity == 0 then
               local known = math.max(0, census:known(index))
               count += known
               power += known * ships.power(hull)
            end
         end
      end
   end
   return count, power
end

-- The cheap warship of a port's menu (the most power for its price), the
-- heavy one (the most power, when it is HEAVY_STEP times the cheap one's),
-- and the ferry that carries the most.
type Choice = {
   cheap: ObjectOption?,
   heavy: ObjectOption?,
   ferry: ObjectOption?,
   fisher: ObjectOption?,
   cheap_power: number,
}
local function line_kind(definition: string?): C3ObjectUsage?
   local fact = world.fact_of(definition)
   if
      fact and (fact.usage == Enums.ObjectUsage.Galley or fact.usage == Enums.ObjectUsage.Frigate)
   then
      return fact.usage
   end
   return nil
end

local function choose(menu: HostOptions): Choice
   local choice: Choice = { cheap_power = 0 }
   local galley: ObjectOption?, frigate: ObjectOption?
   local galley_power, frigate_power, frigate_cost = 0, 0, math.huge
   local value, strongest, room = 0, 0, 0
   for _, entry in menu.options do
      local hull = entry and ships.hull(entry.definition)
      local open = entry
         and (
            entry.access == Enums.EconomyBlockReason.None
            or entry.access == Enums.EconomyBlockReason.InsufficientResources
         )
      if entry and hull and open then
         local price = 0
         for _, cost in entry.costs do
            price += cost.amount
         end
         if hull.fishing then
            choice.fisher = entry
         elseif hull.capacity > 0 then
            if hull.capacity > room then
               choice.ferry, room = entry, hull.capacity
            end
         elseif hull.armed and not hull.fishing then
            local power = ships.power(hull)
            local kind = line_kind(entry.definition)
            if kind == Enums.ObjectUsage.Galley and power > galley_power then
               galley, galley_power = entry, power
            elseif kind == Enums.ObjectUsage.Frigate and price < frigate_cost then
               frigate, frigate_power, frigate_cost = entry, power, price
            end
            if power / math.max(1, price) > value then
               choice.cheap, value, choice.cheap_power = entry, power / math.max(1, price), power
            end
            if power > strongest then
               choice.heavy, strongest = entry, power
            end
         end
      end
   end
   -- The galley fights in line. Some nations offer only a light yacht
   -- before their frigate, or classify a lightly armed mortar ship as a galley.
   if sea.cut then
      if galley and galley_power >= choice.cheap_power then
         choice.cheap, choice.cheap_power = galley, galley_power
      elseif frigate and frigate_power > choice.cheap_power then
         choice.cheap, choice.cheap_power = frigate, frigate_power
      end
   end
   if strongest < choice.cheap_power * HEAVY_STEP then
      choice.heavy = nil
   end
   return choice
end

local doctrine = "line"
local judged = -math.huge
local chosen_at = -math.huge
-- How many warships the fleet wants, and how many of them heavy.
local function judge(cheap_power: number): (number, number)
   local base = if sea.cut or next(sea.across) ~= nil
      then levels.warships
      elseif world.minutes >= WARSHIP_MINUTE then levels.warships * COAST_SHARE
      else 0
   local count, power = ships.enemy_fleet()
   local average = if count > 0 then power / count else 0
   if world.seconds - judged >= DOCTRINE_SECONDS then
      judged = world.seconds
      local next_doctrine = if count > 0
            and count >= base * SWARM_SHARE
            and average <= cheap_power * SWARM_TIMES
         then "swarm"
         elseif count > 0 and average > cheap_power * HEAVY_STEP then "heavy"
         else "line"
      if next_doctrine ~= doctrine and world.seconds - chosen_at >= DOCTRINE_HOLD then
         doctrine, chosen_at = next_doctrine, world.seconds
         c3.report(
            "doctrine",
            { doctrine = doctrine, enemy_ships = count, enemy_power = math.floor(power) }
         )
      end
   end
   local total =
      math.ceil(if doctrine == "swarm" then math.min(base * 2, count * SWARM_TIMES) else base)
   -- A lost sea wants the ships that clear its holders, whatever the level.
   if ships.sea_wanted > 0 and cheap_power > 0 then
      total = math.max(total, math.ceil(ships.sea_wanted / cheap_power))
   end
   local share = HEAVY_SHARE[doctrine] or 0
   if doctrine == "line" and not rich() then
      share = 0
   end
   ships.heavy_wanted = share > 0
   return total, math.floor(total * share + 0.5)
end

-- Keeps one of a ship queued at a port while fewer than wanted stand; a
-- ship the bot needs lacks its price when the budget cannot pay it, and a
-- ship paid from capital draws on the centre fund for it.
local function train(
   port: number,
   option: ObjectOption,
   have: number,
   wanted: number,
   needed: boolean,
   capital: boolean?
): number
   local definition = option.definition
   if definition == nil or have >= wanted then
      return 0
   end
   local items = world.ordered[port]
   if (items and items[definition] or 0) >= QUEUED then
      return 1
   end
   local open = option.access == Enums.EconomyBlockReason.None
   if
      not open
      or not plan.affords(option.costs) and not (capital and plan.draw_capital(option.costs))
   then
      if needed then
         plan.lack(option.costs, 1, definition)
         plan.take(option.costs)
      end
      return 0
   end
   c3.command.production {
      host_id = port,
      kind = Enums.ProductionCommandKind.Enqueue,
      product = definition,
      amount = 1,
   }
   c3.report("ship", { definition = definition })
   plan.take(option.costs)
   return 1
end

function ships.lines()
   if not sea.used() then
      return
   end
   local ports = world.standing(world.ROLE.port)
   if #ports == 0 then
      return
   end
   local ferries = c3.own.objects({ class = Class.Ferry }).count
   local want_ferries = if next(sea.across) == nil
      then 0
      elseif ships.lead then math.clamp(
         math.ceil(#world.soldiers / SOLDIERS_A_FERRY),
         FERRIES,
         MOST_FERRIES
      )
      else FERRIES
   local rows = c3.own.objects { class = Class.Warship }
   local hands = world.economy.peasants
   local want_fishers = if hands then math.ceil(hands.food / FOOD_HANDS_PER_BOAT) else 0
   for port_index, port in ports do
      local menu = c3.own.menu(port.id)
      if menu then
         for _, entry in menu.options do
            world.learn(entry and entry.definition)
         end
         local choice = choose(menu)
         if sea.provisional then
            -- One cheap hull surveys public coasts. Wait for a real
            -- destination before paying for transports or a battle fleet.
            if choice.cheap then
               train(port.id, choice.cheap, rows.count, 1, true, true)
            end
            return
         end
         -- The fleet's make-up: how many warships, and how many of them heavy.
         local want_warships, want_heavy = judge(choice.cheap_power)
         local warships, heavy = rows.count, 0
         for row = 1, rows.count do
            if
               ships.power(ships.hull(world.name(rows:definition(row))))
               >= choice.cheap_power * HEAVY_STEP
            then
               heavy += 1
            end
         end
         -- The first ferry comes before the warships where the sea is the
         -- only way to the enemy: it is what the army waits for. Once a few
         -- warships escort them, ferries come first until they carry most
         -- of the army: an army that waits on its shore for ferries is no
         -- invasion, whatever the fleet. Where the plan lands, the ferries and
         -- the escort's first warships are paid from the centre fund too: a
         -- town on an island saves for a centre it has no ground for.
         local capital = sea.cut and ships.lead
         local fisher = choice.fisher
         if
            sea.cut
            and #ports > 1
            and port_index == #ports
            and warships >= ESCORT_SHIPS
            and ferries > 0
            and fisher
            and fisher.definition
         then
            local boats = c3.own.count(fisher.definition)
            if train(port.id, fisher, boats.completed + boats.queued, want_fishers, false) > 0 then
               continue
            end
         end
         local short = ferries < want_ferries
         -- While the sea is lost the warships come before more ferries: a
         -- ferry built then waits on its shore or sinks with its men.
         if
            ships.sea_wanted > 0
            and choice.cheap
            and warships < want_warships
            and (ferries > 0 or not sea.cut)
         then
            train(port.id, choice.cheap, warships, want_warships, true, sea.cut)
         elseif choice.ferry and sea.cut and ferries == 0 then
            ferries += train(port.id, choice.ferry, ferries, want_ferries, true, capital)
         elseif
            choice.ferry
            and short
            and (warships >= ferries * 2 or warships >= ESCORT_SHIPS)
         then
            ferries += train(port.id, choice.ferry, ferries, want_ferries, sea.cut, capital)
         elseif choice.heavy and heavy < want_heavy and warships < want_warships then
            -- A heavy ship lacks its price only where the enemy's heavy ones
            -- call for it or the match is rich: it is a fortune in wood.
            train(port.id, choice.heavy, heavy, want_heavy, doctrine == "heavy" or rich())
         elseif choice.cheap and warships < want_warships then
            -- The warships the map wants lack their price: the plan of a
            -- land start gathers no wood, and a ship waits for it forever
            -- where the market is not told to buy it.
            train(
               port.id,
               choice.cheap,
               warships,
               want_warships,
               true,
               capital and warships < ESCORT_SHIPS
            )
         elseif choice.ferry then
            ferries += train(port.id, choice.ferry, ferries, want_ferries, sea.cut, capital)
         end
      end
   end
end

-- The research a stronger warship waits for: the port's warships that a
-- research holds back, what each of them requires, and what that research
-- requires in turn, wherever it is offered (the port, the academy, the
-- town centres). Sought only while the fleet's make-up wants heavy ships,
-- one at a time; a price
-- the budget cannot pay is lacked, so the market sells the piled-up food
-- for it.
local HOSTS = { world.ROLE.port, world.ROLE.academy, world.ROLE.center }
local LOOK_SECONDS = 15
local looked = -math.huge
local sought: { option: ResearchOption, host: number }?

-- A research's own id, without its nation: a requirement names it so.
local function bare(id: string?): string
   local name = id or ""
   return string.match(name, "/(.+)$") or name
end

function ships.research()
   local ports = world.standing(world.ROLE.port)
   if not sea.used() or #ports == 0 then
      return
   end
   -- The port's own research that raises how many ships it may have (the
   -- 18th century opens it for most nations) is sought at once when a ship
   -- is held back by that limit, and with the heavy ships' otherwise.
   local port_menu = c3.own.menu(ports[1].id)
   local capped, line_open, line_locked = false, false, false
   for _, entry in (if port_menu then port_menu.options else {}) :: { ObjectOption } do
      capped = capped
         or ships.hull(entry.definition) ~= nil
            and entry.access == Enums.EconomyBlockReason.QuantityLimit
      if sea.cut and line_kind(entry.definition) ~= nil then
         line_open = line_open
            or entry.access == Enums.EconomyBlockReason.None
            or entry.access == Enums.EconomyBlockReason.InsufficientResources
         line_locked = line_locked or entry.access == Enums.EconomyBlockReason.MissingResearch
      end
   end
   local unlock_line = line_locked and not line_open
   if not ships.heavy_wanted and not capped and not unlock_line then
      sought = nil
      table.clear(needed_roles)
      return
   end
   if world.seconds - looked >= LOOK_SECONDS then
      looked = world.seconds
      sought = nil
      -- What each host offers, by the research's own id.
      local offered: { [string]: { option: ResearchOption, host: number } } = {}
      for _, role in HOSTS do
         for _, host in world.standing(role) do
            local menu = c3.own.menu(host.id)
            for _, option in (if menu then menu.research else {}) :: { ResearchOption } do
               offered[bare(option.research)] = offered[bare(option.research)]
                  or { option = option, host = host.id }
            end
         end
      end
      local wanted: { string } = {}
      for _, option in (if port_menu then port_menu.research else {}) :: { ResearchOption } do
         if option.effect == Enums.UpgradeEffectType.HostCapacity then
            wanted[#wanted + 1] = bare(option.research)
         end
      end
      for _, entry in (if port_menu then port_menu.options else {}) :: { ObjectOption } do
         local hull = ships.hull(entry.definition)
         if
            hull
            and hull.armed
            and not hull.fishing
            and entry.access == Enums.EconomyBlockReason.MissingResearch
            and (ships.heavy_wanted or unlock_line and line_kind(entry.definition) ~= nil)
         then
            local found = c3.data.definitions[entry.definition or ""]
            for _, requirement in
               (if found then found.member.requires else {}) :: { C3RequirementView }
            do
               if requirement.research then
                  wanted[#wanted + 1] = bare(requirement.research)
               end
            end
         end
      end
      -- The cheapest research that can start now on the way to one of them.
      local seen: { [string]: boolean } = {}
      local least = math.huge
      while #wanted > 0 do
         local id = table.remove(wanted) :: string
         local offer = offered[id]
         if offer and not seen[id] then
            seen[id] = true
            local access = offer.option.access
            if access == Enums.EconomyBlockReason.MissingBuilding then
               for _, required in offer.option.required_buildings do
                  world.learn(required)
                  local fact = world.fact_of(required)
                  if fact and fact.ai_role ~= 0 then
                     needed_roles[fact.ai_role] = true
                  end
               end
               for _, required in offer.option.required_research do
                  wanted[#wanted + 1] = bare(required)
               end
            elseif access == Enums.EconomyBlockReason.MissingResearch then
               for _, required in offer.option.required_research do
                  wanted[#wanted + 1] = bare(required)
               end
            elseif
               not offer.option.running
               and (
                  access == Enums.EconomyBlockReason.None
                  or access == Enums.EconomyBlockReason.InsufficientResources
               )
            then
               local price = 0
               for _, cost in offer.option.costs do
                  price += cost.amount
               end
               if price < least then
                  sought, least = offer, price
               end
            end
         end
      end
   end
   local offer = sought
   if offer == nil then
      return
   end
   if offer.option.access == Enums.EconomyBlockReason.None and plan.affords(offer.option.costs) then
      c3.command.research { host_id = offer.host, research = offer.option.research }
      c3.report("research", { research = offer.option.research or "", naval = true })
      plan.take(offer.option.costs)
      sought, looked = nil, -math.huge
   else
      -- Its price is kept from the town's other goals only once the food
      -- piled up pays for it twice over; before that the market only buys
      -- toward it.
      plan.lack(offer.option.costs, 1, offer.option.research)
      if (world.stock[Enums.ResourceKind.Food] or 0) >= RICH_FOOD * 2 then
         plan.take(offer.option.costs)
      end
   end
end

return ships
