--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- A force's formation: where each of its parts stands round its anchor,
-- facing one way. The squads of foot that fight hand to hand stand in a
-- line across the facing, the shot in a second line behind them, loose
-- foot behind that, the guns behind the middle and the horse on the wings.
-- A squad keeps its place in the line from one order to the next.
local world = require "@pkg/world"
type Point = world.Point

-- A part of a force that takes one move: a squad, or loose units of one arm.
export type Part = {
   ids: { number },
   size: number,
   arm: "line" | "shot" | "horse" | "guns",
   key: number,
}
export type Slot = { ids: { number }, to: Point, arm: string, key: number }

local layout = {}

-- The width a squad's front takes for each man, the gap between two
-- squads, the widest a row may be before the next row forms behind it and
-- how far behind one row the next stands; how far behind the line the
-- shot, the loose foot and the guns stand, and how far beyond the line's
-- end the horse waits.
local WIDTH_A_MAN = 0.7
local LEAST_WIDTH = 7
local GAP = 1
local ROW_WIDTH = 60
local ROW_DEPTH = 10
local SHOT_BACK = 9
local GUNS_BACK = 8
local WING_GAP = 8

local function width(part: Part): number
   return math.max(LEAST_WIDTH, part.size * WIDTH_A_MAN)
end

-- Lays one row of parts across the facing, the first in the middle and the
-- rest outwards by turns, at a depth behind the anchor. Returns half the
-- row's width.
local function row(
   parts: { Part },
   anchor: Point,
   facing: Point,
   back: number,
   into: { Slot }
): number
   local right = { x = facing.z, z = -facing.x }
   local total = 0
   for _, part in parts do
      total += width(part) + GAP
   end
   total -= GAP
   -- Each place's middle, from the row's left end.
   local at = -total / 2
   local centres: { number } = {}
   for index, part in parts do
      local w = width(part)
      centres[index] = at + w / 2
      at += w + GAP
   end
   -- The first part takes the middle place, the next ones outwards.
   local order: { number } = {}
   for index = 1, #parts do
      order[index] = index
   end
   local middle = (#parts + 1) / 2
   table.sort(order, function(a: number, b: number): boolean
      local da, db = math.abs(a - middle), math.abs(b - middle)
      if da ~= db then
         return da < db
      end
      return a < b
   end)
   for index, part in parts do
      local offset = centres[order[index]]
      local to = {
         x = anchor.x + right.x * offset - facing.x * back,
         z = anchor.z + right.z * offset - facing.z * back,
      }
      into[#into + 1] = { ids = part.ids, to = to, arm = part.arm, key = part.key }
   end
   return total / 2
end

-- Lays parts in rows no wider than a row may be, the first at a depth and
-- the next ones behind it. Returns half the widest row's width and the
-- depth behind the last row.
local function rows(
   parts: { Part },
   anchor: Point,
   facing: Point,
   back: number,
   into: { Slot }
): (number, number)
   if #parts == 0 then
      return 0, back
   end
   table.sort(parts, function(a: Part, b: Part): boolean
      return a.key < b.key
   end)
   local half, depth = 0, back
   local current: { Part }, used = {}, 0
   -- A large army widens its rows so its block stays about twice as wide as
   -- deep; a narrow block of thousands is a column.
   local frontage = 0
   for _, part in parts do
      frontage += width(part) + GAP
   end
   local row_width = math.max(ROW_WIDTH, math.sqrt(frontage * ROW_DEPTH * 2))
   for _, part in parts do
      local w = width(part) + GAP
      if #current > 0 and used + w > row_width then
         half = math.max(half, row(current, anchor, facing, depth, into))
         depth += ROW_DEPTH
         current, used = {}, 0
      end
      current[#current + 1] = part
      used += w
   end
   half = math.max(half, row(current, anchor, facing, depth, into))
   return half, depth + ROW_DEPTH
end

-- The slots of a force's parts round an anchor, facing a unit vector.
function layout.slots(parts: { Part }, anchor: Point, facing: Point): { Slot }
   local by_arm: { [string]: { Part } } = { line = {}, shot = {}, horse = {}, guns = {} }
   for _, part in parts do
      table.insert(by_arm[part.arm], part)
   end
   -- With no line the shot stands in front.
   if #by_arm.line == 0 then
      by_arm.line, by_arm.shot = by_arm.shot, {}
   end
   local slots: { Slot } = {}
   local half, depth = rows(by_arm.line, anchor, facing, 0, slots)
   local shot_half, shot_depth = rows(
      by_arm.shot,
      anchor,
      facing,
      if half > 0 then depth - ROW_DEPTH + SHOT_BACK else 0,
      slots
   )
   half, depth = math.max(half, shot_half), math.max(depth, shot_depth)
   rows(by_arm.guns, anchor, facing, if half > 0 then depth - ROW_DEPTH + GUNS_BACK else 0, slots)
   -- The horse splits into two wings, or stands as one where there is no line.
   local horse = by_arm.horse
   if #horse > 0 then
      local right = { x = facing.z, z = -facing.x }
      local ids: { { number } } = { {}, {} }
      local count = 0
      for _, part in horse do
         for _, id in part.ids do
            count += 1
            table.insert(ids[(count % 2) + 1], id)
         end
      end
      if half == 0 then
         local all = ids[1]
         table.move(ids[2], 1, #ids[2], #all + 1, all)
         slots[#slots + 1] = { ids = all, to = anchor, arm = "horse", key = -1 }
      else
         local reach = half + WING_GAP
         for side = 1, 2 do
            local sign = if side == 1 then -1 else 1
            if #ids[side] > 0 then
               slots[#slots + 1] = {
                  ids = ids[side],
                  arm = "horse",
                  key = -side,
                  to = {
                     x = anchor.x + right.x * reach * sign,
                     z = anchor.z + right.z * reach * sign,
                  },
               }
            end
         end
      end
   end
   return slots
end

-- A unit vector from one point towards another, or the fallback.
function layout.toward(from: Point, to: Point, fallback: Point?): Point
   local dx, dz = to.x - from.x, to.z - from.z
   local length = math.sqrt(dx * dx + dz * dz)
   if length < 1e-3 then
      return fallback or { x = 0, z = 1 }
   end
   return { x = dx / length, z = dz / length }
end

return layout
