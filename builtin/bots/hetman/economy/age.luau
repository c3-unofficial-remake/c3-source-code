--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

local Enums = require "@lib/enums"
local world = require "@pkg/world"
local opening = require "@pkg/opening"
local levels = require "@pkg/levels"
local Access = Enums.EconomyBlockReason

local age = {}
local WORKFORCE = 80
local scanned = false
local advance: string?

local function qualified(country: string, name: string): string
   return if string.find(name, "/", 1, true) then name else country .. "/" .. name
end

local function scan()
   if scanned or world.country == nil then
      return
   end
   local country = world.country
   local nation = c3.data.nations[country]
   if not nation then
      return
   end
   scanned = true
   for _, definition in nation.research do
      if definition.century and definition.enabled then
         advance = qualified(country, definition.id)
         break
      end
   end
end

function age.wanted(): boolean
   scan()
   local delay = if opening.name == "millions"
         or opening.peace_minutes >= 8
         or opening.doctrine == "transition18"
      then 0
      elseif opening.doctrine == "mounted_disruption" then 3
      elseif opening.doctrine == "protected_boom" then 1
      else 0
   return advance ~= nil
      and not opening.apart
      and world.minutes >= levels.age_minute + delay
      and world.built(world.ROLE.center) >= 2
      and #world.peasants + world.miners >= WORKFORCE
end

function age.advance(option: ResearchOption): boolean
   return option.research ~= nil and option.research == advance
end

-- The town centre's menu reports the advance and the buildings needed to
-- unlock it. Follow the actual menu so nations and match rules can differ.
function age.project(): string?
   if not age.wanted() then
      return nil
   end
   for _, center in world.standing(world.ROLE.center) do
      local menu = c3.own.menu(center.id)
      for _, option in (if menu then menu.research else {}) :: { ResearchOption } do
         if not age.advance(option) then
            continue
         end
         if option.access == Access.MissingBuilding then
            for _, name in option.required_buildings do
               if c3.own.count(name).all == 0 then
                  return name
               end
            end
         elseif
            option.access == Access.ResearchCompleted and world.count(world.ROLE.barracks18) == 0
         then
            return world.of_role[world.ROLE.barracks18]
         end
         return nil
      end
   end
   return nil
end

return age
