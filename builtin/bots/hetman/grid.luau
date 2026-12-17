--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Objects bucketed by square cells, so a question about what stands near a
-- point reads the cells round it, not every object: with the whole map
-- seen late in a game there are tens of thousands of hostile ones.
local grid = {}

-- A cell's objects and, by the same index, where each stands.
export type Cell<T> = { items: { T }, xs: { number }, zs: { number } }
export type Grid<T> = {
   size: number,
   cells: { [number]: Cell<T> },
   -- The cells any object is in, so a ring search knows where to stop.
   low_x: number,
   low_z: number,
   high_x: number,
   high_z: number,
   count: number,
}

local function key(x: number, z: number): number
   return (x + 32768) * 65536 + z + 32768
end

function grid.new<T>(size: number): Grid<T>
   return {
      size = size,
      cells = {},
      low_x = math.huge,
      low_z = math.huge,
      high_x = -math.huge,
      high_z = -math.huge,
      count = 0,
   }
end

function grid.add<T>(into: Grid<T>, item: T, x: number, z: number)
   local cx, cz = math.floor(x / into.size), math.floor(z / into.size)
   local at = key(cx, cz)
   local cell = into.cells[at]
   if cell == nil then
      cell = { items = {}, xs = {}, zs = {} }
      into.cells[at] = cell
   end
   local index = #cell.items + 1
   cell.items[index], cell.xs[index], cell.zs[index] = item, x, z
   into.count += 1
   if cx < into.low_x then
      into.low_x = cx
   end
   if cx > into.high_x then
      into.high_x = cx
   end
   if cz < into.low_z then
      into.low_z = cz
   end
   if cz > into.high_z then
      into.high_z = cz
   end
end

-- The key of a point's cell, and the cell of a key: a cell's neighbours
-- are its key plus or minus grid.COLUMN and 1.
grid.COLUMN = 65536
function grid.key_of<T>(from: Grid<T>, x: number, z: number): number
   return key(math.floor(x / from.size), math.floor(z / from.size))
end

function grid.cell<T>(from: Grid<T>, at: number): Cell<T>?
   return from.cells[at]
end

-- The cells that reach within radius of a point; the caller weighs each
-- object of them.
function grid.near<T>(from: Grid<T>, x: number, z: number, radius: number): { Cell<T> }
   local found: { Cell<T> } = {}
   if from.count == 0 then
      return found
   end
   local size = from.size
   local low_x, high_x =
      math.max(from.low_x, math.floor((x - radius) / size)),
      math.min(from.high_x, math.floor((x + radius) / size))
   local low_z, high_z =
      math.max(from.low_z, math.floor((z - radius) / size)),
      math.min(from.high_z, math.floor((z + radius) / size))
   local cells = from.cells
   for cx = low_x, high_x do
      for cz = low_z, high_z do
         local cell = cells[key(cx, cz)]
         if cell then
            found[#found + 1] = cell
         end
      end
   end
   return found
end

-- The squared distance from a point to the nearest object within a
-- squared limit, and that object; math.huge and nil with none. The cells
-- are read ring by ring outwards from the point's.
function grid.nearest<T>(from: Grid<T>, x: number, z: number, limit: number?): (number, T?)
   local best, found = limit or math.huge, nil
   if from.count == 0 then
      return math.huge, nil
   end
   local size, cells = from.size, from.cells
   local cx, cz = math.floor(x / size), math.floor(z / size)
   local last = math.max(cx - from.low_x, from.high_x - cx, cz - from.low_z, from.high_z - cz)
   for ring = 0, last do
      for gx = math.max(cx - ring, from.low_x), math.min(cx + ring, from.high_x) do
         local edge = gx == cx - ring or gx == cx + ring
         local step = if edge or ring == 0 then 1 else 2 * ring
         local gz = cz - ring
         while gz <= cz + ring do
            local cell = cells[key(gx, gz)]
            if cell then
               local xs, zs = cell.xs, cell.zs
               for index, item in cell.items do
                  local dx, dz = xs[index] - x, zs[index] - z
                  local squared = dx * dx + dz * dz
                  if squared < best or (found == nil and squared == best) then
                     best, found = squared, item
                  end
               end
            end
            gz += step
         end
      end
      -- Every cell of the next ring is a ring's width off at the least.
      local reach = ring * size
      if best <= reach * reach then
         break
      end
   end
   if found == nil then
      return math.huge, nil
   end
   return best, found
end

-- Whether any object is within a squared distance of a point.
function grid.any<T>(from: Grid<T>, x: number, z: number, squared: number): boolean
   if from.count == 0 then
      return false
   end
   if squared == math.huge then
      return true
   end
   local distance = grid.nearest(from, x, z, squared)
   return distance <= squared
end

return grid
