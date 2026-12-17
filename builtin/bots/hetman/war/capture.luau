--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The army has reached an undefended building. Keep squads intact and
-- send only nearby loose troops that can actually take ownership.
local Enums = require "@lib/enums"
local vec = require "@lib/vec"
local world = require "@pkg/world"
local intel = require "@pkg/war/intel"
local units = require "@pkg/units"

local capture = {}
local MAX_PARTY = 12

function capture.order(soldiers: { world.Entity }, row: SeenRows): (number?, number?)
   if world.economy.peace or not row:visible(1) or not row:hostile(1) then
      return nil, nil
   end
   local fact = world.fact_of(world.name(row:definition(1)))
   if not fact or not fact.capturable then
      return nil, nil
   end
   local at = row:position(1)
   local target = { x = at.x, z = at.z }
   local radius = c3.data.rules.capture_radius
   if
      radius <= 0
      or intel.near(target, math.max(24, radius * 2)) > 0
      or c3.query.danger(at, Enums.ObjectMedium.Land).buildings > 0
   then
      return nil, nil
   end
   local limit = math.min(MAX_PARTY, math.floor(#soldiers / 4))
   if limit == 0 then
      return nil, nil
   end
   local near, party = {} :: { number }, {} :: { number }
   local land = world.landmass(target)
   for _, unit in soldiers do
      if unit.squad_id ~= 0 or units.owner(unit.id) ~= "force" or not unit.can_receive_orders then
         continue
      end
      local distance = world.distance(unit, target)
      if distance > 36 or world.landmass(unit) ~= land then
         continue
      end
      local definition = c3.data.definitions[unit.definition]
      local rules = definition and definition.object.capture
      if not rules or not rules.captures or rules.capturable then
         continue
      end
      if distance < radius then
         table.insert(near, unit.id)
         if #near >= limit then
            break
         end
      elseif #party < limit then
         table.insert(party, unit.id)
      end
   end
   local id = row:id(1)
   if #near > 0 then
      c3.report("capture", { target = id, party = #near, phase = "attempt" })
      return near[1],
         c3.command.combat {
            unit_ids = near,
            target_id = id,
            kind = Enums.CombatEntityCommandKind.Capture,
         }
   end
   if #party == 0 then
      return nil, nil
   end
   c3.report("capture", { target = id, party = #party, phase = "approach" })
   return party[1], c3.command.move { unit_ids = party, to = vec.xz(target.x, target.z) }
end

return capture
