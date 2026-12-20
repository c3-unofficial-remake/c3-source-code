--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Hetman. One think: see the match, pick the stance, give each force its
-- goal and let it act as one body, then run the town: the economy in
-- economy/ and naval/, the war's layers in war/ (sight, strategy, forces,
-- force, layout, squads, landing).
local Enums = require "@lib/enums"
local world = require "@pkg/world"
local units = require "@pkg/units"
local settlements = require "@pkg/economy/settlements"
local treasury = require "@pkg/economy/treasury"
local plan = require "@pkg/plan"
local levels = require "@pkg/levels"
local opening = require "@pkg/opening"
local lines = require "@pkg/economy/lines"
local build = require "@pkg/economy/build"
local workers = require "@pkg/economy/workers"
local claims = require "@pkg/economy/claims"
local market = require "@pkg/economy/market"
local research = require "@pkg/economy/research"
local walls = require "@pkg/economy/walls"
local towers = require "@pkg/economy/towers"
local intel = require "@pkg/war/intel"
local scars = require "@pkg/war/scars"
local picture = require "@pkg/war/picture"
local sight = require "@pkg/war/sight"
local enemies = require "@pkg/strategy/enemies"
local posture = require "@pkg/strategy/posture"
local memory = require "@pkg/strategy/memory"
local head = require "@pkg/strategy/head"
local strategy = require "@pkg/war/strategy"
local squads = require "@pkg/war/squads"
local orders = require "@pkg/war/orders"
local posts = require "@pkg/war/posts"
local forces = require "@pkg/war/forces"
local detachment = require "@pkg/war/detachment"
local wallguard = require "@pkg/war/wallguard"
local ports = require "@pkg/naval/ports"
local ships = require "@pkg/naval/ships"
local sea = require "@pkg/naval/sea"
local fleet = require "@pkg/naval/fleet"
local metrics = require "@pkg/metrics"

local MATURE_WORKERS = 64
-- The detachment thinks this often, in game seconds.
local DETACHMENT_SECONDS = 5
local detached_at = -math.huge
local catalog_ready = false
local state_loaded = false

-- Lost mines and claims are retaken, and raiders on own ground met, by a
-- detachment of soldiers near home; while the main army is out at a target
-- its soldiers are not taken, and with a strong enemy on own ground the
-- detachment keeps clear of its front. It weighs every soldier, so it
-- thinks every few seconds, not every turn.
local function detach()
   if world.seconds - detached_at < DETACHMENT_SECONDS then
      return
   end
   detached_at = world.seconds
   local guard, main = forces.by_job.guard, forces.by_job.main
   local front: picture.Group? = nil
   if guard and picture.intruding > guard.strength * levels.press then
      for _, group in picture.groups do
         if front == nil or group.force > front.force then
            front = group
         end
      end
   end
   local committed: { [number]: boolean }? = nil
   local goal = main and main.goal
   if main and goal and goal.kind == "attack" then
      local ids: { [number]: boolean } = {}
      for _, unit in main.units do
         ids[unit.id] = true
      end
      committed = ids
   end
   detachment.think(front, committed)
end

function think(turn: number)
   local events = world.receive(c3.events(), turn % levels.stride == 0)
   if not events then
      return
   end
   if not catalog_ready then
      world.prepare_catalog()
      catalog_ready = true
      -- A seat that takes over a running town without a saved state must
      -- not sell its opening stock again.
      local founding = turn <= levels.stride
         and c3.own.objects({ limit = MATURE_WORKERS }).count < MATURE_WORKERS
      if not founding and not state_loaded then
         market.skip_opening()
      end
   end
   local economy = world.observe(events)
   if economy.result ~= Enums.PlayerResult.Playing then
      return
   end
   units.sync(world.by_id)
   intel.update()
   scars.observe()
   workers.protect()
   claims.think()
   sea.think()
   opening.think()
   if #world.soldiers == 0 and world.built(world.ROLE.center) == 0 then
      -- A fresh settlement starts its first centre on its first turn.
      plan.begin(world.stock)
      build.think()
      workers.think()
      build.place()
      return
   end

   -- The war first: a think cut short has given the forces their orders.
   picture.think(if walls.closed then walls.inside else nil)
   sight.think()
   enemies.think()
   memory.prune()
   strategy.think(memory.momentum())
   -- Hetman's posts, as Hetman runs them: soldiers stationed at the mines
   -- and the gaps of own ground. They are part of its economy: without
   -- them the town learns its far deposits late and its opening stalls.
   orders.think()
   posts.think(false)
   squads.think()
   forces.think()
   detach()
   wallguard.think()
   forces.draw()
   sight.draw()
   metrics.think()

   fleet.think()
   ports.observe()
   treasury.observe()
   build.survey()
   plan.begin(world.stock)
   -- Where the sea is the only way to the enemy the ships are paid before
   -- the troops: the lines would spend every coin on soldiers who wait on
   -- their shore for ferries the port never affords.
   ships.lead = strategy.plan == "naval" or sea.provisional
   -- While the enemy's warships hold the sea the fleet is paid first too:
   -- no wave sails until it can clear them (naval/fleet).
   local ships_first = ships.lead or ships.sea_wanted > 0
   if ships_first then
      ships.lines()
   end
   lines.peasants()
   research.budget()
   lines.troops()
   lines.cavalry()
   lines.officers()
   local another_depot = lines.guns()
   lines.raiders()
   lines.mercenaries()
   -- Hetman sizes ferries to the army only once its fleet leads; the naval
   -- plan lands without waiting for a fleet, so ferries follow the army.
   if not ships_first then
      ships.lines()
   end
   ships.research()
   research.think(true)
   build.think(another_depot)
   walls.think()
   research.think(false)
   -- Towers take only what every other goal left this think.
   towers.think()
   lines.settle()
   workers.think()
   market.think()
   build.place()
end

type Saved = {
   ports: ports.Saved?,
   intel: intel.Saved?,
   enemies: enemies.Saved?,
   posture: posture.Saved?,
   memory: memory.Saved?,
   head: head.Saved?,
   claims: claims.Saved?,
   posts: posts.Saved?,
   opening: opening.Saved?,
   market: market.Saved?,
   deepened_at: number?,
   settlement: settlements.Saved?,
   forces: forces.Saved?,
   detachment: detachment.Saved?,
   plan: { plan: string, since: number }?,
}

function save(): Saved
   return {
      ports = ports.save(),
      intel = intel.save(),
      enemies = enemies.save(),
      posture = posture.save(),
      memory = memory.save(),
      head = head.save(),
      claims = claims.save(),
      posts = posts.save(),
      opening = opening.save(),
      market = market.save(),
      deepened_at = research.save(),
      settlement = settlements.save(),
      forces = forces.save(),
      detachment = detachment.save(),
      plan = strategy.save(),
   }
end

function load(state: Saved)
   state_loaded = true
   ports.load(state.ports)
   settlements.load(state.settlement)
   if state.opening then
      opening.load(state.opening)
   end
   if state.market then
      market.load(state.market)
   end
   if state.intel then
      intel.load(state.intel)
   end
   if state.enemies then
      enemies.load(state.enemies)
   end
   if state.posture then
      posture.load(state.posture)
   end
   if state.memory then
      memory.load(state.memory)
   end
   if state.head then
      head.load(state.head)
   end
   if state.claims then
      claims.load(state.claims)
   end
   if state.posts then
      posts.load(state.posts)
   end
   research.load(state.deepened_at)
   if state.forces then
      forces.load(state.forces)
   end
   if state.detachment then
      detachment.load(state.detachment)
   end
   strategy.load(state.plan)
end
