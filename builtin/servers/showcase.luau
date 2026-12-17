--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The showcase room, a room server script: AI seats
-- that play each other on a fresh map for anyone in the room browser to
-- watch. It seats and starts the room's match with nobody in it; once the
-- result's grace ends the server quits, and its supervisor's restart
-- starts the next. Arguments
-- (-c3-script-args):
--   bot    the AI's bot type (hetman/hard)
--   seats  how many AI play, each on a team of its own (4)
--   limit  the time limit's preset (minutes60)
local server = require "@engine/server"

return function(args: { [string]: string })
   local bot = args.bot or "hetman/hard"
   local seats = {}
   for team = 1, tonumber(args.seats) or 4 do
      table.insert(seats, { bot = bot, team = team })
   end
   server.room.setup {
      rules = {
         victory = "score",
         ["time-limit"] = args.limit or "minutes60",
         spectators = "open",
         ["spectator-delay"] = "none",
      },
      seats = seats,
   }
   server.room.start()
end
