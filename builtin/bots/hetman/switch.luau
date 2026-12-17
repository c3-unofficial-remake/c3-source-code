--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- A switch that does not flip-flop: it turns on once the reason to enter
-- has held a while, and off once the reason to leave has held a while,
-- each reason the caller's own threshold, and it stays in each state a
-- least time. Callers keep the enter threshold above the leave one, so a
-- reading near one threshold does not turn it back and forth; a decision
-- that flipped on one threshold each think sent an army out and back, a
-- gate shut and open, and a crew from its work and back.
local world = require "@pkg/world"

export type Switch = {
   on: boolean,
   -- When it last changed, and how often it has over the match.
   since: number,
   flips: number,
   -- Since when the reason to change has held, while it holds.
   pending: number?,
}

-- enter_after, leave_after: how long the reason to turn on or off must
-- hold first; least_on, least_off: the least time in each state.
export type Timing = {
   enter_after: number?,
   leave_after: number?,
   least_on: number?,
   least_off: number?,
}

local switch = {}

function switch.new(on: boolean?): Switch
   return { on = on == true, since = -math.huge, flips = 0, pending = nil }
end

-- Steps the switch by this think's readings: enter, whether the reason to
-- turn on holds; leave, whether the reason to turn off holds. Returns
-- whether it changed.
function switch.step(s: Switch, enter: boolean, leave: boolean, timing: Timing): boolean
   local now = world.seconds
   local wants = if s.on then leave else enter
   if not wants then
      s.pending = nil
      return false
   end
   local pending = s.pending or now
   s.pending = pending
   local after = (if s.on then timing.leave_after else timing.enter_after) or 0
   local least = (if s.on then timing.least_on else timing.least_off) or 0
   if now - pending < after or now - s.since < least then
      return false
   end
   s.on, s.since, s.pending = not s.on, now, nil
   s.flips += 1
   return true
end

-- Sets the switch at once, for a cause that overrides its timing.
function switch.set(s: Switch, on: boolean)
   if s.on == on then
      return
   end
   s.on, s.since, s.pending = on, world.seconds, nil
   s.flips += 1
end

return switch
