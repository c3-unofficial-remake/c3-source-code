--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The bot API: `c3`, bound to the bot's own seat. The server runs this
-- once in a bot's fresh state with the seat, its host functions and the
-- row set accessors (c3rows.g.luau), before it freezes the globals and loads
-- the bot's script. c3.d.luau declares what a script sees of it, group by
-- group.
local seat: BotSeat, host: any, rows: any = ...

math.randomseed(seat.seed)
table.freeze(seat)

local function set(kind: any, data: buffer?, count: number?): any
   if data == nil then
      return nil
   end
   return setmetatable({ buffer = data, count = count }, kind)
end

-- A buffer of float64 ids, as a list.
local function ids(data: buffer, count: number): { number }
   local list = table.create(count)
   for index = 1, count do
      list[index] = buffer.readf64(data, (index - 1) * 8)
   end
   return list
end

local function submit(commands: { Command }): { number }
   return host.submit { commands = commands }
end

local function log(...: any)
   local parts = table.pack(...)
   for index = 1, parts.n do
      parts[index] = tostring(parts[index])
   end
   host.log(table.concat(parts, " "))
end

local function readonly()
   error("c3's data is read-only", 2)
end

-- A table whose fields are built by build the first time one is read, then
-- kept; build answers nil while there is nothing to keep yet.
local function lazy(build: () -> { [string]: any }?, extra: { [string]: any }?): any
   local fields: { [string]: any }? = nil
   return setmetatable({}, {
      __index = function(_, key)
         if extra and extra[key] ~= nil then
            return extra[key]
         end
         if fields == nil then
            fields = build()
         end
         return if fields then fields[key] else nil
      end,
      __newindex = readonly,
      __metatable = false,
   })
end

-- A list of the gameplay data: each row built by the host the first time it
-- is read, by position or id, then kept; it counts against the script's
-- own memory, as anything it keeps does.
local function list(field: string, count: number): any
   local kept = {}
   local function row(key: any): any
      local found = kept[key]
      if found ~= nil or (type(key) ~= "number" and type(key) ~= "string") then
         return found
      end
      local record, position = host.data(field, key)
      if record == nil then
         return nil
      end
      kept[position] = record
      local id = (record :: any).id
      if type(id) == "string" then
         kept[id] = record
      end
      if field == "definitions" then
         kept[(record :: any).name] = record
      end
      return record
   end
   return setmetatable({}, {
      __index = function(_, key)
         return row(key)
      end,
      __newindex = readonly,
      __len = function()
         return count
      end,
      __iter = function()
         local index = 0
         return function(): (number?, any)
            index += 1
            if index > count then
               return nil
            end
            return index, row(index)
         end
      end,
      __metatable = false,
   })
end

-- The gameplay data: a list is a lazy list, any other field one record,
-- each built when first read.
local fields = {}
local data = setmetatable({}, {
   __index = function(_, field)
      local found = fields[field]
      if found ~= nil or type(field) ~= "string" then
         return found
      end
      local value = host.data(field)
      if value == nil then
         return nil
      end
      found = if type(value) == "number" then list(field, value) else value
      fields[field] = found
      return found
   end,
   __newindex = readonly,
   __metatable = false,
})

-- The match's rules as key and value, kept once the server has handed them.
local rules = lazy(function()
   local found = host.rules()
   if #found.rules == 0 then
      return nil
   end
   local settings = {}
   for _, rule in found.rules do
      settings[rule.key] = rule.value
   end
   return { settings = table.freeze(settings), peace_end_tick = found.peace_end_tick }
end)

-- The public map: its grid once the match has one, the areas with it.
local map = lazy(function()
   local ok, found = pcall(host.map)
   if not ok then
      return nil
   end
   local areas = host.areas()
   found.areas = table.freeze {
      cells = areas.cells,
      areas = set(rows.AreaRows, areas.areas, areas.count),
      rims = areas.rims,
   }
   return found
end, {
   starts = function()
      return set(rows.StartRows, host.starts())
   end,
   shores = function(filter: ShoreFilter?)
      return set(rows.ShoreRows, host.shores(filter))
   end,
   chokes = function(filter: ChokeFilter?)
      return set(rows.ChokeRows, host.chokes(filter))
   end,
})

local own = table.freeze {
   economy = host.economy,
   count = function(definition: number | string): OwnCount
      local all, completed, queued = host.count(definition)
      return { all = all, completed = completed, queued = queued }
   end,
   objects = function(filter: OwnFilter?)
      return set(rows.OwnRows, host.own(filter))
   end,
   object = function(id: number)
      local found, count, mine = host.object(id)
      if found == nil or not mine then
         return nil
      end
      return set(rows.OwnRows, found, count)
   end,
   squads = function()
      return set(rows.SquadRows, host.squads())
   end,
   squad_members = function(id: number)
      return ids(host.squad_units(id))
   end,
   army_members = function(id: number)
      return ids(host.army_units(id))
   end,
   queue = function(host_id: number?)
      return set(rows.QueueRows, host.queue(host_id))
   end,
   menu = host.menu,
}

local seen = table.freeze {
   revealed = host.revealed,
   objects = function(filter: SeenFilter?)
      return set(rows.SeenRows, host.known(filter))
   end,
   weighted_sum = host.weighted_sum,
   object = function(id: number)
      local found, count, mine = host.object(id)
      if found == nil or mine then
         return nil
      end
      return set(rows.SeenRows, found, count)
   end,
   census = function(slot: number)
      return set(rows.CensusRows, host.census(slot))
   end,
   armies = function(filter: ArmyFilter?)
      return set(rows.ArmyRows, host.armies(filter))
   end,
   army = function(id: number): ArmyLookup
      local found, count, fate, into = host.army(id)
      if found == nil then
         return { fate = fate, into = into }
      end
      return { army = set(rows.ArmyRows, found, count) }
   end,
   patches = function(filter: PatchFilter?)
      return set(rows.PatchRows, host.patches(filter))
   end,
   deposits = function(filter: DepositFilter?)
      return set(rows.DepositRows, host.deposits(filter))
   end,
}

local query = table.freeze {
   route = function(from: vector, to: vector, options: RouteOptions?): Route
      local reachable, length, danger, points, count =
         host.route(from, to, options and options.medium, options)
      local route: Route = { reachable = reachable, length = length, danger = danger }
      if points then
         local waypoints = table.create(count)
         for index = 1, count do
            local at = (index - 1) * 8
            waypoints[index] =
               vector.create(buffer.readf32(points, at), 0, buffer.readf32(points, at + 4))
         end
         route.waypoints = waypoints
      end
      return route
   end,
   distances = host.distances,
   ground_height = host.ground_height,
   danger = host.danger,
   danger_area = function(point: vector, radius: number, medium: C3ObjectMedium?): DangerArea
      local highest, mean = host.danger_area(point, radius, medium)
      return { highest = highest, mean = mean }
   end,
   fire_sources = function(point: vector, medium: C3ObjectMedium?, limit: number?)
      return set(rows.SourceRows, host.fire_sources(point, medium, limit))
   end,
   cluster = function(filter: ClusterFilter?, gap: number)
      return set(rows.ClusterRows, host.cluster(filter, gap))
   end,
   safe_point = host.safe_point,
   layer = host.layer,
   build_points = function(filter: BuildPointFilter)
      return set(rows.BuildPointRows, host.build_points(filter))
   end,
   placement = function(filter: PlacementFilter)
      return set(rows.PlacementRows, host.placement(filter))
   end,
   base_spots = function(filter: BaseSpotFilter?): BaseSpots
      local found, count, routes = host.base_spots(filter)
      return { spots = set(rows.BaseSpotRows, found, count), routes = routes }
   end,
}

local api = {
   seat = seat,
   engine = table.freeze(host.engine()),
   rules = rules,
   data = data,

   own = own,
   seen = seen,
   map = map,
   query = query,

   turn = function(): Clock
      local tick, turn, index, rate, ticks = host.turn()
      return {
         tick = tick,
         turn = turn,
         index_tick = index,
         ticks_per_second = rate,
         turn_ticks = ticks,
      }
   end,
   events = function()
      return set(rows.EventRows, host.events())
   end,

   submit = submit,
   command = rows.command(submit),
   report = host.report,
   draw = host.draw,
   log = log,
}

-- Set here, before the server freezes the globals.
local globals: any = _G
globals.c3, globals.print = table.freeze(api), log

-- How the server calls into the script.
return function(entry: (...any) -> ...any, ...: any): ...any
   return entry(...)
end
