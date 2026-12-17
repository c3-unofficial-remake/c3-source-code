--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Where a field lies in a row set's buffer, found once by asking the set's
-- own accessor over a probe: a loop over tens of thousands of rows reads
-- the buffer in place, a call less a field a row, and stays right when the
-- row layout changes.
local layout = {}

type Read = (rows: any, index: number) -> any

local function find(
   read: Read,
   stride: number,
   width: number,
   write: (buffer, number) -> (),
   matches: (any) -> boolean
): number
   for offset = 0, stride - width do
      local probe = buffer.create(stride)
      write(probe, offset)
      if matches(read({ buffer = probe, count = 1 }, 1)) then
         return offset
      end
   end
   error "a row field the bot reads in place is not in its row"
end

function layout.u8(read: Read, stride: number): number
   return find(read, stride, 1, function(b: buffer, at: number)
      buffer.writeu8(b, at, 201)
   end, function(value: any): boolean
      return value == 201 or value == true
   end)
end

function layout.i32(read: Read, stride: number): number
   return find(read, stride, 4, function(b: buffer, at: number)
      buffer.writei32(b, at, 1234567)
   end, function(value: any): boolean
      return value == 1234567
   end)
end

function layout.f64(read: Read, stride: number): number
   return find(read, stride, 8, function(b: buffer, at: number)
      buffer.writef64(b, at, 987654.25)
   end, function(value: any): boolean
      return value == 987654.25
   end)
end

-- A point's x; its z is the float after it.
function layout.point(read: Read, stride: number): number
   local offset = find(read, stride, 8, function(b: buffer, at: number)
      buffer.writef32(b, at, 321.5)
      buffer.writef32(b, at + 4, 654.5)
   end, function(value: any): boolean
      return value.x == 321.5 and value.z == 654.5
   end)
   return offset
end

return layout
