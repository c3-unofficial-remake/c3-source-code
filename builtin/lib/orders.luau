--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Orders as the local player gives them, through the client's command
-- path, typed: for an exact order with no cursor.
-- Units are IDs or a set of the client's; a point is on the ground.
-- Each answers nil when the order went, else why not. A scripted order
-- shows no formation preview: a right drag with cinema.drag shows one,
-- as a player's does.
local client = require "@engine/client"
local enums = require "@lib/enums"

export type Units = { number } | client.Set
export type Queue = "replace" | "append"
export type MoveOptions = {
   -- The formation by its number (server.catalog.formations), the line when left out.
   formation: number?,
   -- The way the units face once there; from their middle to the point when left out.
   facing: vector?,
   queue: Queue?,
   -- Attack what they meet on the way.
   attack: boolean?,
   patrol: boolean?,
}

local orders = {}

local function queued(queue: Queue?): any
   return if queue == "append" then enums.OrderQueueMode.Append else enums.OrderQueueMode.Replace
end

local function send(command: any, units: Units?): string?
   if units ~= nil and type(units) == "userdata" then
      return client.submit(command, units :: client.Set)
   end
   return client.submit(command)
end

local function ids(units: Units): { number }
   return if type(units) == "userdata" then {} else units :: { number }
end

function orders.move(units: Units, to: vector, options: MoveOptions?): string?
   local given: MoveOptions = options or {}
   return send({
      move = {
         unit_ids = ids(units),
         to = to,
         facing = given.facing,
         formation = given.formation,
         queue = queued(given.queue),
         attack_move = given.attack,
         patrol = given.patrol,
      },
   }, units)
end

function orders.attack(units: Units, target: number, queue: Queue?): string?
   return send(
      { attack = { unit_ids = ids(units), target_id = target, queue = queued(queue) } },
      units
   )
end

function orders.gather(units: Units, target: number, queue: Queue?): string?
   return send(
      { gather = { unit_ids = ids(units), target_id = target, queue = queued(queue) } },
      units
   )
end

-- Builds the object (a "country/name" or the builders' country's name) at a point.
function orders.build(builders: Units, definition: string, at: vector, queue: Queue?): string?
   return send({
      construct = {
         builder_ids = ids(builders),
         definition = definition,
         ground = at,
         queue = queued(queue),
      },
   }, builders)
end

function orders.board(units: Units, ferry: number): string?
   return send({ board = { unit_ids = ids(units), ferry = ferry } }, units)
end

-- Unloads every passenger of the ferry where it stands.
function orders.unload(ferry: number): string?
   return client.submit {
      production = { host_id = ferry, kind = enums.ProductionCommandKind.UnloadAll },
   }
end

-- Queues amount of a product ("country/name") at a host.
function orders.produce(host: number, product: string, amount: number?): string?
   return client.submit {
      production = {
         host_id = host,
         kind = enums.ProductionCommandKind.Enqueue,
         product = product,
         amount = amount or 1,
      },
   }
end

return table.freeze(orders)
