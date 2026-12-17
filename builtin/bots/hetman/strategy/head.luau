--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Strategic head above the forces (EISBot / Ontanon strategy-tactics split):
-- coordinates the goal tree, place memory, and active operations, translating
-- the highest-EV operations into directives for the existing war/forces layer
-- and steering scouts toward unseen enemy towns and far-mine rings.
local vec = require "@lib/vec"
local world = require "@pkg/world"
type Point = world.Point
local force = require "@pkg/war/force"
type Force = force.Force
type Job = force.Job
type Goal = force.Goal
local strategy = require "@pkg/war/strategy"
local enemies = require "@pkg/strategy/enemies"
local posture = require "@pkg/strategy/posture"
local goals = require "@pkg/strategy/goals"

export type Saved = {
   goals: goals.Saved,
}

local head = {}

local SCOUT_REFRESH = 120
local RING_RADIUS = 85
local RING_ANGLES = 6
local scouted_ring: { [string]: number } = {}
local ring_cursor = 0

function head.think(by_job: { [string]: Force })
   goals.think(by_job, posture.current)
end

function head.preempt(job: Job)
   goals.abort(job, true)
end

-- The goal of the force's operation; with none, whether to look for one
-- and why the plan holds.
function head.directive(f: Force, land: number): (Goal?, boolean, string?)
   local decision = goals.plan_for(
      f,
      posture.current,
      strategy.stance,
      strategy.wanted,
      land,
      world.seconds < strategy.peace_end
   )
   if decision.kind == "hold" or decision.kind == "replan" then
      return nil, decision.kind == "replan", decision.reason
   end
   local op = decision.operation
   local kind: "hold" | "attack" = if op.op_kind == "expand"
         and op.defence == 0
         and op.target_id == nil
      then "hold"
      else "attack"
   return {
      kind = kind,
      key = op.key,
      x = op.x,
      z = op.z,
      target = op.target_id,
      why = op.why .. " (" .. (posture.current :: string) .. ")",
   },
      false
end

-- Prioritizes scouting targets that feed the enemy model under fair fog:
-- unseen enemy starts first, then stale starts, then far-mine rings around
-- enemy towns.
function head.scout_target(land: number): (Point?, string?)
   if world.revealed then
      return nil, nil
   end
   local now = world.seconds
   -- 1. Any living enemy on this landmass not yet scouted.
   for _, enemy in enemies.list do
      if
         enemy.alive
         and enemy.start
         and world.landmass(enemy.start) == land
         and enemy.scouted_at == 0
      then
         local key = "head:scout-start:" .. enemy.slot
         if now - (scouted_ring[key] or -math.huge) >= 60 then
            scouted_ring[key] = now
            return world.ground(enemy.start, land), key
         end
      end
   end
   -- 2. Stale enemy start.
   local oldest_enemy: enemies.EnemyModel?, oldest_at = nil, math.huge
   for _, enemy in enemies.list do
      if
         enemy.alive
         and enemy.start
         and world.landmass(enemy.start) == land
         and enemy.scouted_at < oldest_at
         and now - enemy.scouted_at >= SCOUT_REFRESH
      then
         oldest_enemy, oldest_at = enemy, enemy.scouted_at
      end
   end
   if oldest_enemy and oldest_enemy.start then
      local key = "head:recheck:" .. oldest_enemy.slot
      if now - (scouted_ring[key] or -math.huge) >= SCOUT_REFRESH then
         scouted_ring[key] = now
         return world.ground(oldest_enemy.start, land), key
      end
   end
   -- 3. Far-mine ring around the primary enemy to uncover outer mines & ports.
   local primary = enemies.primary
   if primary and primary.alive and primary.start and world.landmass(primary.start) == land then
      for step = 1, RING_ANGLES do
         local idx = (ring_cursor + step - 1) % RING_ANGLES
         local angle = idx * (2 * math.pi / RING_ANGLES)
         local pt: Point = {
            x = primary.start.x + math.cos(angle) * RING_RADIUS,
            z = primary.start.z + math.sin(angle) * RING_RADIUS,
         }
         local grounded = world.ground(pt, land)
         local key = "head:ring:" .. primary.slot .. ":" .. idx
         if
            world.landmass(grounded) == land
            and now - (scouted_ring[key] or -math.huge) >= SCOUT_REFRESH
         then
            ring_cursor = (idx + 1) % RING_ANGLES
            scouted_ring[key] = now
            return grounded, key
         end
      end
   end
   return nil, nil
end

function head.draw()
   local primary = enemies.primary
   local profile = if primary then primary.profile :: string else "none"
   c3.draw {
      at = vec.xz(world.home.x, world.home.z),
      text = "posture=" .. (posture.current :: string) .. " enemy=" .. profile,
      color = 0x60e0ff,
   }
   for _, op in goals.active do
      c3.draw {
         at = vec.xz(op.x, op.z),
         radius = 12,
         color = if op.memory_kind == "far_mine" then 0xffa020 else 0xff40c0,
      }
      c3.draw {
         at = vec.xz(op.x, op.z),
         text = op.why .. " ev=" .. math.round(op.ev),
         color = 0xffd080,
      }
   end
end

function head.save(): Saved
   return { goals = goals.save() }
end

function head.load(saved: Saved)
   table.clear(scouted_ring)
   ring_cursor = 0
   goals.load(saved.goals)
end

return head
