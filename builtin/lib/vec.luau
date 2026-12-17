--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Points on the ground as vectors with y 0. Vector
-- arithmetic, vector.magnitude and vector.normalize work on them as they are.
local vec = {}

function vec.xz(x: number, z: number): vector
   return vector.create(x, 0, z)
end

function vec.flat(v: vector): vector
   return vector.create(v.x, 0, v.z)
end

-- The distance on the ground, whatever y either has.
function vec.dist(a: vector, b: vector): number
   local dx, dz = a.x - b.x, a.z - b.z
   return math.sqrt(dx * dx + dz * dz)
end

return table.freeze(vec)
