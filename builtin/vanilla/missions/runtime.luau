--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- A mission's progression: it reads the imported trigger tables and runs
-- them over the engine's services, @engine/mission for the mission's own
-- and @engine/server for the match's.
local world = require "@engine/mission"
local server = require "@engine/server"
local entities = require "@engine/server/entities"
local Enums = require "@lib/enums"
local E = entities.expr
local SE = entities.entity
local C = world.enums.MissionConditionKind
local A = world.enums.MissionActionKind
local Compare = world.enums.MissionComparison

type Point = { x: number, y: number }
type Area = world.C3MissionAreaData
type Condition = world.C3MissionConditionData
type Action = world.C3MissionActionData
type Trigger = world.C3MissionTriggerData
type Tables = { countries: { { index: number, nation_id: string } } }

type Custom = {
   run: (name: string, argument: string) -> number,
   save: () -> { [string]: unknown },
   load: (saved: { [string]: unknown }) -> (),
   bind: (groups: (number) -> { number }, slots: (number) -> number?) -> (),
}
type Progress = {
   triggerActive: { boolean },
   triggerActiveTime: { number },
   flags: { boolean },
   counters: { number },
   timerStarted: { boolean },
   timerFinished: { boolean },
   timerDurationMs: { number },
   timerStartTime: { number },
   objectiveVisible: { boolean },
   objectiveDone: { boolean },
   objectiveGameTime: { number },
   resultExecuteCount: { number },
   zoneMarkers: { [string]: { MarkerProp: string, Position: Point } },
   groupMarkers: { [string]: string },
}
type State = {
   version: number,
   difficulty: number,
   initialStateExecuted: boolean,
   rngState: number,
   authority: Progress,
   recipients: { [string]: Progress },
   groups: { { [string]: boolean } },
   zoneCenter: { Point },
   zoneSize: { Point },
   playerAiEnabled: { boolean },
   openDialogs: { [string]: number },
   revealedZones: { [string]: { area: Area, player: number } },
   unplayableEntities: { [string]: boolean },
   stateDirty: boolean,
   scriptGlobals: { [string]: unknown },
}

local RESOURCES = { "food", "wood", "stone", "gold", "iron", "coal" }
local RESOURCE_KINDS = {
   server.enums.ResourceKind.Food,
   server.enums.ResourceKind.Wood,
   server.enums.ResourceKind.Stone,
   server.enums.ResourceKind.Gold,
   server.enums.ResourceKind.Iron,
   server.enums.ResourceKind.Coal,
}

local function compare(actual: number, comparison: world.MissionComparison, target: number): boolean
   if comparison == Compare.Equal then
      return actual == target
   end
   if comparison == Compare.NotEqual then
      return actual ~= target
   end
   if comparison == Compare.Greater then
      return actual > target
   end
   if comparison == Compare.GreaterOrEqual then
      return actual >= target
   end
   if comparison == Compare.Less then
      return actual < target
   end
   if comparison == Compare.LessOrEqual then
      return actual <= target
   end
   return false
end

local function center(area: Area): vector
   return vector.create(area.x, 0, area.y)
end

-- A revealed area's sight: half its larger side, never under a few cells.
local function revealRadius(area: Area): number
   return math.max(math.max(area.width, area.height) * 0.5, 8)
end

return function(custom: Custom, difficulty: number, tables: Tables)
   local def = world.definition()

   -- Players by their index in the mission, slots by the match.
   local playerOfSlot: { [number]: number } = {}
   for index, player in ipairs(def.players) do
      if player.slot ~= 0 and playerOfSlot[player.slot] == nil then
         playerOfSlot[player.slot] = index - 1
      end
   end
   local function slotOf(player: number): number?
      local entry = def.players[player + 1]
      return if entry ~= nil and entry.slot ~= 0 then entry.slot else nil
   end
   local liveTeams: { [number]: number } = {}
   local liveCountries: { [number]: string } = {}
   for _, slot in ipairs(server.match.slots()) do
      liveTeams[slot.slot] = slot.team
      liveCountries[slot.slot] = slot.country
   end
   local function teamOfSlot(slot: number): number
      local live = liveTeams[slot]
      if live ~= nil then
         return live
      end
      local player = playerOfSlot[slot]
      return if player ~= nil then def.players[player + 1].team else -1
   end
   local function teamOf(player: number): number
      local slot = slotOf(player)
      if slot ~= nil and liveTeams[slot] ~= nil then
         return liveTeams[slot]
      end
      local entry = def.players[player + 1]
      return if entry ~= nil then entry.team else -1
   end
   -- The mission's players a person or a bot plays now, in order.
   local function recipients(): { number }
      local seen: { [number]: boolean } = {}
      local found: { number } = {}
      for _, seat in ipairs(world.seats()) do
         local player = playerOfSlot[seat.slot]
         if player ~= nil and not seen[player] then
            seen[player] = true
            found[#found + 1] = player
         end
      end
      table.sort(found)
      return found
   end
   local function primaryHuman(): number
      for _, seat in ipairs(world.seats()) do
         local player = playerOfSlot[seat.slot]
         if seat.human and player ~= nil then
            return player
         end
      end
      return 0
   end
   local function playersInTeam(team: number): number
      local count = 0
      for _, seat in ipairs(world.seats()) do
         if teamOfSlot(seat.slot) == team then
            count += 1
         end
      end
      return count
   end
   -- The original country index of the nation a player plays: its slot's
   -- country as the match seated it, else the mission's.
   local function countryOf(player: number): number
      local entry = def.players[player + 1]
      if entry == nil then
         return -1
      end
      local nation = if entry.slot ~= 0 and liveCountries[entry.slot] ~= nil
         then liveCountries[entry.slot]
         else entry.nation_id
      for _, country in ipairs(tables.countries) do
         if string.lower(country.nation_id) == string.lower(nation) then
            return country.index
         end
      end
      return -1
   end
   local function nationOf(player: number, given: string): string?
      if given ~= "" then
         return given
      end
      local entry = def.players[player + 1]
      return if entry ~= nil and entry.nation_id ~= "" then entry.nation_id else nil
   end

   local function initialProgress(recipient: boolean): Progress
      local progress: Progress = {
         triggerActive = {},
         triggerActiveTime = {},
         flags = {},
         counters = {},
         timerStarted = {},
         timerFinished = {},
         timerDurationMs = {},
         timerStartTime = {},
         objectiveVisible = {},
         objectiveDone = {},
         objectiveGameTime = {},
         resultExecuteCount = {},
         zoneMarkers = {},
         groupMarkers = {},
      }
      for i, trigger in ipairs(def.triggers) do
         local client = false
         for _, c in ipairs(trigger.conditions) do
            if c.active and c.kind == C.NetIsClient then
               client = true
            end
         end
         progress.triggerActive[i] = trigger.initial_active and (not recipient or client)
         progress.triggerActiveTime[i] = trigger.initial_active_time
      end
      for i, flag in ipairs(def.flags) do
         progress.flags[i] = flag.initial_active
      end
      for i, counter in ipairs(def.counters) do
         progress.counters[i] = counter.initial_value
      end
      for i, timer in ipairs(def.timers) do
         progress.timerStarted[i], progress.timerFinished[i] =
            timer.initial_started, timer.initial_finished
         progress.timerDurationMs[i], progress.timerStartTime[i] =
            timer.duration_ms, timer.start_time_seconds
      end
      for i, objective in ipairs(def.objectives) do
         progress.objectiveVisible[i], progress.objectiveDone[i] =
            objective.initial_visible, objective.initial_done
         progress.objectiveGameTime[i] = objective.game_time
      end
      for i, result in ipairs(def.results) do
         progress.resultExecuteCount[i] = result.initial_execute_count
      end
      return progress
   end
   local state: State = {
      version = 3,
      difficulty = if difficulty >= 0 then difficulty else def.default_difficulty,
      initialStateExecuted = false,
      rngState = 0x9E3779B9,
      authority = initialProgress(false),
      recipients = {},
      groups = {},
      zoneCenter = {},
      zoneSize = {},
      playerAiEnabled = {},
      openDialogs = {},
      revealedZones = {},
      unplayableEntities = {},
      stateDirty = true,
      scriptGlobals = {},
   }
   if def.is_battle then
      for _, player in ipairs(recipients()) do
         state.recipients[tostring(player)] = initialProgress(true)
      end
   end
   local progress = state.authority
   local scope = -1
   -- A player who joins a battle after it began gets its own progress then.
   local function recipientProgress(player: number): Progress
      local key = tostring(player)
      local found = state.recipients[key]
      if found == nil then
         found = initialProgress(true)
         state.recipients[key] = found
         state.stateDirty = true
      end
      return found
   end
   local function inContext(player: number, callback: () -> ())
      local previous, previousScope = progress, scope
      progress = if player < 0 then state.authority else recipientProgress(player)
      scope = player
      local failure: unknown = nil
      -- The failure keeps where it happened: the context's rethrow would lose it.
      local ok = xpcall(callback, function(reason: unknown)
         failure = debug.traceback(tostring(reason), 2)
      end)
      progress, scope = previous, previousScope
      if not ok then
         error(tostring(failure), 0)
      end
   end
   -- The slot whose players see what the context shows; 0 for every player.
   local function audience(): number
      return if scope >= 0 then slotOf(scope) or 0 else 0
   end
   for i, group in ipairs(def.groups) do
      local members: { [string]: boolean } = {}
      for _, id in ipairs(group.initial_members) do
         members[id] = true
      end
      state.groups[i] = members
   end
   for i, zone in ipairs(def.zones) do
      state.zoneCenter[i], state.zoneSize[i] =
         { x = zone.center.x, y = zone.center.z }, { x = zone.size.x, y = zone.size.z }
   end
   for i, player in ipairs(def.players) do
      state.playerAiEnabled[i] = player.is_ai
   end

   local function amount(value: number, useCounter: boolean, index: number): number
      return if useCounter and progress.counters[index + 1] ~= nil
         then progress.counters[index + 1]
         else value
   end
   local function timeMs(value: number, source: Condition | Action): number
      return amount(
         value,
         source.use_counter_as_amount or source.use_counter_as_time,
         source.use_counter_index
      )
   end
   local function run(name: string, argument: string): number?
      if not table.find(def.script_names, string.lower(name)) then
         return nil
      end
      return custom.run(name, argument)
   end
   -- Whether other humans play: what a dialog's hold or a reload waits for.
   -- A battle's online and offline conditions never read it: a battle is
   -- always online to them, so it plays offline against AI too.
   local onlineSession = false
   local function groupIds(index: number): { string }
      local result: { string } = {}
      local group = state.groups[index + 1]
      if group then
         for id in pairs(group) do
            result[#result + 1] = id
         end
      end
      table.sort(result, function(a: string, b: string): boolean
         return (tonumber(a) :: number) < (tonumber(b) :: number)
      end)
      return result
   end
   local function area(index: number): Area?
      local at, size = state.zoneCenter[index + 1], state.zoneSize[index + 1]
      if not at or not size then
         return nil
      end
      return { x = at.x, y = at.y, width = size.x, height = size.y }
   end
   local function addMembers(index: number, ids: { string })
      local group = state.groups[index + 1]
      if group then
         for _, id in ipairs(ids) do
            group[id] = true
         end
         state.stateDirty = true
      end
   end
   local function liveGroup(index: number): { string }
      return world.find { candidates = groupIds(index), idle = false }
   end
   custom.bind(function(index: number): { number }
      local result: { number } = {}
      for _, id in ipairs(liveGroup(index)) do
         result[#result + 1] = assert(tonumber(id))
      end
      return result
   end, slotOf)

   -- The living units by owner, owners in the order their first unit comes.
   local function byOwner(ids: { string }): ({ number }, { [number]: { number } })
      local owners = world.owners { units = ids }
      local order: { number } = {}
      local units: { [number]: { number } } = {}
      for i, owner in ipairs(owners) do
         if owner ~= 0 then
            local list = units[owner]
            if list == nil then
               list = {}
               units[owner] = list
               order[#order + 1] = owner
            end
            list[#list + 1] = assert(tonumber(ids[i]))
         end
      end
      return order, units
   end
   local function eachOwner(ids: { string }, give: (slot: number, units: { number }) -> Command)
      local order, units = byOwner(ids)
      for _, slot in ipairs(order) do
         server.submit(slot, give(slot, units[slot]))
      end
   end
   local function eachHost(ids: { string }, give: (slot: number, host: number) -> Command?)
      local order, units = byOwner(ids)
      for _, slot in ipairs(order) do
         for _, host in ipairs(units[slot]) do
            local command = give(slot, host)
            if command ~= nil then
               server.submit(slot, command)
            end
         end
      end
   end
   local function average(ids: { string }): Point?
      local bounds = world.bounds { units = ids, average = true, radius = 0 }
      return if bounds ~= nil then { x = bounds.x, y = bounds.y } else nil
   end
   -- The moves this tick's actions gave by unit, which the units hold only
   -- from the next tick.
   local issued: { [number]: { to: vector, attack: boolean } } = {}
   -- Remembers a move for the units sent it that take one: a building, or a
   -- unit on its way into or out of a host, stays where it stands.
   local function issue(units: { number }, to: vector, attack: boolean)
      local components = server.components
      for _, id in ipairs(units) do
         if
            components.UnitOrder(id) ~= nil
            and components.ExitCorridor(id) == nil
            and components.TransportCorridor(id) == nil
            and components.Interior(id) == nil
         then
            issued[id] = { to = to, attack = attack }
         end
      end
   end
   -- Where the living units stand once their moves end, on average, and
   -- whether most of the moving ones attack-move: a turn keeps the move
   -- under way rather than stopping the units where they are.
   local function endPoint(ids: { string }): (Point?, boolean)
      local owners = world.owners { units = ids }
      local x, y, count, moving, attacking = 0, 0, 0, 0, 0
      local standing: { string } = {}
      for i, id in ipairs(ids) do
         if owners[i] == 0 then
            continue
         end
         local unit = assert(tonumber(id))
         local move = issued[unit]
         if move == nil then
            for _, order in server.components.UnitOrder(unit) or ({} :: { server.UnitOrder }) do
               if order.kind == server.enums.UnitOrderKind.Move then
                  local flag: number = server.enums.UnitOrderFlags.AttackMove :: any
                  move = { to = order.destination, attack = bit32.band(order.flags, flag) ~= 0 }
               end
            end
         end
         if move == nil then
            standing[#standing + 1] = id
            continue
         end
         x, y, count, moving = x + move.to.x, y + move.to.z, count + 1, moving + 1
         if move.attack then
            attacking += 1
         end
      end
      local at = if #standing > 0 then average(standing) else nil
      if at ~= nil then
         x, y, count = x + at.x * #standing, y + at.y * #standing, count + #standing
      end
      if count == 0 then
         return nil, false
      end
      return { x = x / count, y = y / count }, attacking * 2 > moving
   end
   -- The living unit of a hostile slot within the area nearest its centre.
   local function nearestEnemy(slot: number, zone: Area): number?
      local hostile: { any } = {}
      for other in pairs(liveTeams) do
         if other ~= slot and server.diplomacy.hostile(slot, other) then
            hostile[#hostile + 1] = E.eq(SE.slot, other)
         end
      end
      if #hostile == 0 then
         return nil
      end
      local owned = if #hostile == 1 then hostile[1] else E.or_(table.unpack(hostile))
      local inside = E.and_(
         owned,
         E.ge(SE.position.x, zone.x - zone.width * 0.5),
         E.le(SE.position.x, zone.x + zone.width * 0.5),
         E.ge(SE.position.z, zone.y - zone.height * 0.5),
         E.le(SE.position.z, zone.y + zone.height * 0.5)
      )
      return entities.all():filter(inside):nearest(center(zone))
   end

   local function pause()
      world.pause(not onlineSession and next(state.openDialogs) ~= nil)
   end
   local allowedResults: (number, number, boolean) -> { number }
   local now = 0
   -- A dialog for the context's audience, or for one peer.
   local function show(query: number, peer: number)
      local entry = def.queries[query + 1]
      local allowed = allowedResults(query, now, onlineSession)
      local answers: { world.C3MissionAnswerData } = {}
      for _, index in ipairs(entry.result_indices) do
         local result = def.results[index + 1]
         if result ~= nil then
            answers[#answers + 1] = {
               result = index,
               text = { table = result.lang_table, key = result.lang_key },
               enabled = table.find(allowed, index) ~= nil,
            }
         end
      end
      world.dialog {
         slot = audience(),
         peer = peer,
         query = query,
         text = { table = entry.lang_table, key = entry.lang_key },
         portrait = entry.portrait,
         answers = answers,
         paused = not onlineSession,
      }
   end
   local function close()
      world.dialog { slot = audience(), peer = -1, query = -1 }
   end
   local function open(query: number)
      if def.queries[query + 1] == nil then
         return
      end
      state.openDialogs[tostring(scope)] = query
      pause()
      show(query, -1)
   end
   local function publishContext()
      local team = teamOf(if scope >= 0 then scope else primaryHuman())
      local view = {
         slot = audience(),
         difficulty = state.difficulty,
         table = def.lang_table,
         name = def.mission_name,
         objectives = {} :: { world.C3MissionObjectiveData },
         markers = {} :: { world.C3MissionMarkerData },
         reveals = {} :: { world.C3MissionRevealData },
         unplayable = {} :: { string },
      }
      for i, visible in ipairs(progress.objectiveVisible) do
         if visible then
            local entry = def.objectives[i]
            view.objectives[#view.objectives + 1] = {
               index = i - 1,
               text = { table = entry.lang_table, key = entry.lang_key },
               done = progress.objectiveDone[i],
               time = progress.objectiveGameTime[i],
            }
         end
      end
      local function markerKey(key: string): (number, number)
         local parts = string.split(key, ",")
         return assert(tonumber(parts[1])), assert(tonumber(parts[2]))
      end
      for key, marker in pairs(progress.zoneMarkers) do
         local index, kind = markerKey(key)
         view.markers[#view.markers + 1] = {
            index = index,
            kind = kind,
            prop = marker.MarkerProp,
            x = marker.Position.x,
            y = marker.Position.y,
         }
      end
      for key, prop in pairs(progress.groupMarkers) do
         local index, kind = markerKey(key)
         view.markers[#view.markers + 1] = {
            index = 10000 + index,
            kind = kind,
            prop = prop,
            x = 0,
            y = 0,
            entities = groupIds(index),
         }
      end
      for _, reveal in pairs(state.revealedZones) do
         if reveal.player < 0 or teamOf(reveal.player) == team then
            view.reveals[#view.reveals + 1] =
               { x = reveal.area.x, y = reveal.area.y, radius = revealRadius(reveal.area) }
         end
      end
      for id in pairs(state.unplayableEntities) do
         view.unplayable[#view.unplayable + 1] = id
      end
      world.publish(view)
   end
   local function publish()
      if def.is_battle then
         for player in pairs(state.recipients) do
            inContext(assert(tonumber(player)), publishContext)
         end
      else
         publishContext()
      end
      state.stateDirty = false
   end
   local function updateZones()
      for i, zone in ipairs(def.zones) do
         if not zone.link_group or not state.groups[zone.linked_group_index + 1] then
            continue
         end
         local bounds = world.bounds {
            units = groupIds(zone.linked_group_index),
            average = zone.use_average,
            radius = zone.add_radius,
         }
         if bounds then
            state.zoneCenter[i] = { x = bounds.x, y = bounds.y }
            state.zoneSize[i] = { x = bounds.width, y = bounds.height }
         end
      end
   end
   local function randomSigned(): number
      local value = state.rngState
      value = bit32.bxor(value, bit32.lshift(value, 13))
      value = bit32.bxor(value, bit32.rshift(value, 17))
      value = bit32.bxor(value, bit32.lshift(value, 5))
      state.rngState = value
      return value / 4294967295 * 2 - 1
   end
   -- Reveals a zone to a player of the mission, or to every human one.
   local function reveal(zone: Area, player: number)
      local radius = revealRadius(zone)
      local slot = if player >= 0 then slotOf(player) else nil
      if slot ~= nil then
         world.reveal(slot, zone.x, zone.y, radius)
         return
      end
      for i, entry in ipairs(def.players) do
         if entry.slot ~= 0 and (not entry.is_ai or i == 1) then
            world.reveal(entry.slot, zone.x, zone.y, radius)
         end
      end
   end

   local function hasCondition(trigger: Trigger, online: boolean): boolean
      local exists = false
      for _, condition in ipairs(trigger.conditions) do
         if not condition.active or condition.kind == C.None or condition.kind == C.Undefined then
            continue
         end
         exists = true
         if not def.is_battle then
            break
         end
         if condition.kind == C.NetIsOffline then
            return false
         end
      end
      return exists
   end

   -- What a condition reads of the world.
   local function measure(c: Condition): number
      local kind = c.kind
      local current = if scope >= 0 then scope else primaryHuman()
      if kind == C.NetCurrentPlayer then
         return current
      end
      if kind == C.NetCurrentPlayerTeam then
         return teamOf(current)
      end
      if kind == C.NetCurrentPlayerPosition then
         return countryOf(current)
      end
      if kind == C.NetCountOfPlayersInTeam then
         return playersInTeam(progress.counters[c.counter_index + 1] or c.player_index)
      end
      local slot = slotOf(c.player_index)
      if kind == C.PlayerResources then
         local field = RESOURCES[c.resource + 1]
         -- Only a seated side keeps a stock.
         if slot == nil or field == nil or liveTeams[slot] == nil then
            return 0
         end
         return (server.economy.stock(slot) :: any)[field]
      end
      local zone = area(c.zone_index)
      if kind == C.UnitsCountInGroup then
         return world.count { units = groupIds(c.group_index), buildings = true }
      end
      if kind == C.UnitsCountOfGroupInZone then
         return if zone
            then world.count { units = groupIds(c.group_index), area = zone, buildings = true }
            else 0
      end
      if kind == C.UnitsCountOfActingInGroup then
         return world.count { units = groupIds(c.group_index), buildings = true, acting = true }
      end
      if kind == C.UnitsCountInZone then
         return if zone then world.count { area = zone, buildings = c.state } else 0
      end
      if slot == nil then
         return 0
      end
      if kind == C.UnitsCountOfPlayerInZone then
         return if zone
            then world.count { area = zone, slots = { slot }, buildings = c.state }
            else 0
      end
      if kind == C.UnitsCountOfPlayer then
         return world.count { slots = { slot }, buildings = c.state }
      end
      if kind == C.UnitsCountOfPlayerInGroup then
         return world.count { units = groupIds(c.group_index), slots = { slot }, buildings = true }
      end
      if kind == C.UnitsCountOfPlayerTeamInZone then
         local team = teamOf(c.player_index)
         if zone == nil or team < 0 then
            return 0
         end
         local slots: { number } = {}
         for other, otherTeam in pairs(liveTeams) do
            if otherTeam == team then
               slots[#slots + 1] = other
            end
         end
         return world.count { area = zone, slots = slots, buildings = c.state }
      end
      error("No mission world query for " .. tostring(kind))
   end

   local function condition(c: Condition, trigger: number, at: number, online: boolean): boolean
      local kind = c.kind
      local value = amount(c.amount, c.use_counter_as_amount, c.use_counter_index)
      if kind == C.TriggerIsActive then
         return progress.triggerActive[c.trigger_index + 1] == true
      end
      if kind == C.TriggerIsNotActive then
         return progress.triggerActive[c.trigger_index + 1] == false
      end
      if kind == C.FlagActive then
         return progress.flags[c.flag_index + 1] == true
      end
      if kind == C.FlagNotActive then
         return progress.flags[c.flag_index + 1] == false
      end
      if kind == C.TimerFinished then
         return progress.timerFinished[c.timer_index + 1] == true
      end
      if kind == C.TimerNotFinished then
         return progress.timerFinished[c.timer_index + 1] == false
      end
      if kind == C.Difficulty then
         return state.difficulty == c.difficulty
      end
      if kind == C.CounterValue then
         local counter = progress.counters[c.counter_index + 1]
         return counter ~= nil and compare(counter, c.comparison, value)
      end
      if kind == C.TriggerIsActiveTime then
         local currentTime, referenced =
            progress.triggerActiveTime[trigger + 1], progress.triggerActiveTime[c.trigger_index + 1]
         return currentTime ~= nil
            and currentTime > 0
            and referenced ~= nil
            and (at - referenced) * 1000 >= timeMs(c.time_ms, c)
      end
      if kind == C.ResultExecutedCount then
         local count = progress.resultExecuteCount[c.result_index + 1]
         return count ~= nil and compare(count, c.comparison, value)
      end
      if kind == C.NetIsServer then
         return scope < 0
      end
      if kind == C.NetIsClient then
         return scope >= 0
      end
      if kind == C.NetIsOnline then
         return true
      end
      if kind == C.NetIsOffline then
         return false
      end
      if kind == C.NetIsQueryDialogVisible then
         return (state.openDialogs[tostring(scope)] ~= nil or state.openDialogs["-1"] ~= nil)
            == c.state
      end
      if kind == C.ExecuteState then
         local result = run(c.execute_state, c.string_register)
         return result ~= nil and compare(result, c.comparison, value)
      end
      local actual = measure(c)
      if
         kind == C.NetCurrentPlayer
         or kind == C.NetCurrentPlayerPosition
         or kind == C.NetCurrentPlayerTeam
      then
         return actual == value
      end
      return compare(actual, c.comparison, value)
   end

   local function conditions(trigger: Trigger, index: number, at: number, online: boolean): boolean
      local ok, previous = true, true
      for j, c in ipairs(trigger.conditions) do
         local before, after = trigger.conditions[j - 1], trigger.conditions[j + 1]
         local prevOr = before ~= nil and before.kind == C.LogicalOr or c.kind == C.LogicalOr
         local nextOr = after ~= nil and after.kind == C.LogicalOr or c.kind == C.LogicalOr
         if nextOr then
            previous = ok
         end
         if c.active and c.kind ~= C.None and c.kind ~= C.Undefined and c.kind ~= C.LogicalOr then
            ok = condition(c, index, at, online)
         end
         if not ok and prevOr and previous then
            ok = previous
         end
         if not ok and not prevOr and not previous then
            break
         end
         if not ok and not nextOr then
            break
         end
      end
      return ok
   end

   allowedResults = function(query: number, time: number, online: boolean): { number }
      local allowed: { number } = {}
      for _, index in ipairs(def.queries[query + 1].result_indices) do
         local result = def.results[index + 1]
         if not result then
            continue
         end
         local trigger = def.result_triggers[result.result_trigger_index + 1]
         if not trigger or conditions(trigger, -1, time, online) then
            allowed[#allowed + 1] = index
         end
      end
      return allowed
   end

   local function presentationTargets(): { Progress }
      local targets = { progress }
      if def.is_battle and scope < 0 then
         for _, player in ipairs(recipients()) do
            targets[#targets + 1] = recipientProgress(player)
         end
      end
      return targets
   end

   -- An action that changes the match rather than the mission's own state.
   local function effect(a: Action, value: number)
      local kind = a.kind
      local units = groupIds(a.group_index)
      local zone = area(a.zone_index)
      local slot = slotOf(a.player_index)
      local function hosts(give: (slot: number, host: number) -> Command?)
         eachHost(units, give)
      end
      if kind == A.ResourceAdd or kind == A.ResourceRemove or kind == A.ResourceSet then
         local field = RESOURCES[a.resource + 1]
         if slot == nil or field == nil or liveTeams[slot] == nil then
            return
         end
         local current = (server.economy.stock(slot) :: any)[field] :: number
         local next = if kind == A.ResourceAdd
            then current + value
            elseif kind == A.ResourceRemove then current - value
            else value
         world.set_resource(slot, RESOURCE_KINDS[a.resource + 1], math.max(0, next))
      elseif kind == A.CameraMoveToZone then
         if zone then
            world.camera(audience(), zone.x, zone.y, math.max(0, a.time_ms / 1000))
         end
      elseif kind == A.SaveSave then
         world.save()
      elseif kind == A.SaveLoad then
         world.reload()
      elseif kind == A.DebugLog or kind == A.DebugMessage then
         if a.string_register ~= "" then
            print("[Mission] " .. a.string_register)
         end
      elseif kind == A.MapRevealZone then
         if zone then
            local recipient = if scope >= 0 then scope else a.player_index
            reveal(zone, recipient)
            local key = table.concat({
               tostring(recipient),
               tostring(zone.x),
               tostring(zone.y),
               tostring(zone.width),
               tostring(zone.height),
            }, ":")
            state.revealedZones[key] = { area = zone, player = recipient }
            state.stateDirty = true
         end
      elseif kind == A.SelectionClear then
         world.select(audience(), { units = {} }, true)
      elseif kind == A.SelectionAddGroup then
         world.select(audience(), { units = units }, false)
      elseif kind == A.SelectionAddUnitsInZone then
         if zone then
            world.select(audience(), { units = world.find { area = zone, idle = false } }, false)
         end
      elseif
         kind == A.PlayerSetAsEnemy
         or kind == A.PlayerSetAsAlly
         or kind == A.PlayerSetAsNeutral
      then
         local other = slotOf(a.target_player_index)
         if slot ~= nil and other ~= nil then
            local hostile = kind == A.PlayerSetAsEnemy
            server.diplomacy.set(slot, other, hostile)
            server.diplomacy.set(other, slot, hostile)
         end
         state.stateDirty = true
      elseif kind == A.PlayerUnitsChangePlayer then
         if slot ~= nil then
            world.transfer({ units = units }, slot)
         end
      elseif kind == A.UnitsKillGroup then
         eachOwner(units, function(_: number, ids: { number }): Command
            return { delete = { entity_ids = ids } }
         end)
      elseif kind == A.UnitsDestroyGroup then
         local group = state.groups[a.group_index + 1]
         for _, id in ipairs(world.destroy { units = units }) do
            if group then
               group[id] = nil
            end
         end
      elseif kind == A.UnitsCreateUnits then
         -- A player without a country spawns the first country's unit of that name.
         local nation = nationOf(a.player_index, a.nation_id) or ""
         if slot ~= nil and zone ~= nil and a.unit_sid ~= "" and value > 0 then
            addMembers(
               a.group_index,
               world.spawn {
                  slot = slot,
                  definition = nation .. "/" .. a.unit_sid,
                  x = zone.x,
                  y = zone.y,
                  count = value,
                  facing = a.direction_radians,
               }
            )
         end
      elseif kind == A.UnitsMakeUnplayable or kind == A.UnitsMakePlayable then
         local playable = kind == A.UnitsMakePlayable
         world.playable({ units = units }, playable)
         for _, id in ipairs(liveGroup(a.group_index)) do
            if playable then
               state.unplayableEntities[id] = nil
            else
               state.unplayableEntities[id] = true
            end
         end
         state.stateDirty = true
      elseif kind == A.OrderSetUnitsInvisible or kind == A.OrderSetUnitsVisible then
         world.visible({ units = units }, kind == A.OrderSetUnitsVisible)
      elseif kind == A.CountryUnitProduceEnable or kind == A.CountryUnitProduceDisable then
         local nation = nationOf(a.player_index, a.nation_id)
         if slot ~= nil and nation ~= nil and a.unit_sid ~= "" then
            world.allow(slot, nation .. "/" .. a.unit_sid, kind == A.CountryUnitProduceEnable)
         end
      elseif
         kind == A.CountryUpgradeEnable
         or kind == A.CountryUpgradeDisable
         or kind == A.CountryMakeUpgradeInstantly
      then
         local nation = nationOf(a.player_index, a.nation_id)
         if slot == nil or nation == nil or a.upgrade_id == "" then
            return
         end
         local research = nation .. "/" .. a.upgrade_id
         if kind == A.CountryMakeUpgradeInstantly then
            world.complete_research(slot, research)
         else
            world.allow_research(slot, research, kind == A.CountryUpgradeEnable)
         end
      elseif kind == A.OrderMoveToZone or kind == A.OrderAttackZone then
         if zone then
            local attack = kind == A.OrderAttackZone
            eachOwner(units, function(_: number, ids: { number }): Command
               issue(ids, center(zone), attack)
               return { move = { unit_ids = ids, to = center(zone), attack_move = attack } }
            end)
         end
      elseif kind == A.OrderFindAndAttackEnemyInZone then
         if zone then
            eachOwner(units, function(owner: number, ids: { number }): Command
               local target = nearestEnemy(owner, zone)
               if target ~= nil then
                  return { attack = { unit_ids = ids, target_id = target } }
               end
               issue(ids, center(zone), true)
               return { move = { unit_ids = ids, to = center(zone), attack_move = true } }
            end)
         end
      elseif kind == A.OrderAttackGroup then
         local target = world.find({ candidates = groupIds(a.target_group_index), idle = false })[1]
         if target ~= nil then
            eachOwner(units, function(_: number, ids: { number }): Command
               return { attack = { unit_ids = ids, target_id = assert(tonumber(target)) } }
            end)
         end
      elseif
         kind == A.OrderStandGround
         or kind == A.OrderCancelStandGround
         or kind == A.OrderEnableSearchEnemy
         or kind == A.OrderDisableSearchEnemy
         or kind == A.OrderDismissSquadsInGroup
      then
         local command = if kind == A.OrderStandGround
            then Enums.CombatEntityCommandKind.HoldPosition
            elseif
               kind == A.OrderCancelStandGround
            then Enums.CombatEntityCommandKind.ReleasePosition
            elseif kind == A.OrderEnableSearchEnemy then Enums.CombatEntityCommandKind.EnableAttack
            elseif
               kind == A.OrderDisableSearchEnemy
            then Enums.CombatEntityCommandKind.DisableAttack
            else Enums.CombatEntityCommandKind.DisbandSquad
         eachOwner(units, function(_: number, ids: { number }): Command
            return { combat = { unit_ids = ids, kind = command :: any } }
         end)
      elseif kind == A.OrderSetDirectionToZone or kind == A.OrderSetDirectionToAngle then
         local at, attack = endPoint(units)
         if at == nil then
            return
         end
         local facing: vector
         if kind == A.OrderSetDirectionToAngle then
            facing = vector.create(math.sin(a.direction_radians), 0, math.cos(a.direction_radians))
         elseif zone ~= nil then
            local towards = vector.create(zone.x - at.x, 0, zone.y - at.y)
            facing = if vector.magnitude(towards) > 0
               then vector.normalize(towards)
               else vector.create(0, 0, 1)
         else
            return
         end
         local to = vector.create(at.x, 0, at.y)
         eachOwner(units, function(_: number, ids: { number }): Command
            issue(ids, to, attack)
            return { move = { unit_ids = ids, to = to, facing = facing, attack_move = attack } }
         end)
      elseif kind == A.OrderMoveToZoneInstantly then
         local at = average(units)
         if zone ~= nil and at ~= nil then
            world.shift({ units = units }, zone.x - at.x, zone.y - at.y)
         end
      elseif kind == A.OrderArtilleryAttackZoneCenterWithDispersion then
         if zone == nil then
            return
         end
         local order, owned = byOwner(units)
         for _, owner in ipairs(order) do
            local target = vector.create(
               zone.x + randomSigned() * zone.width * 0.5,
               0,
               zone.y + randomSigned() * zone.height * 0.5
            )
            local ids: { string } = {}
            for _, id in ipairs(owned[owner]) do
               ids[#ids + 1] = tostring(id)
            end
            local origin = average(ids)
            if origin ~= nil then
               local towards = target - vector.create(origin.x, 0, origin.y)
               local facing = if vector.magnitude(towards) > 0
                  then vector.normalize(towards)
                  else vector.create(0, 0, 1)
               server.submit(owner, {
                  move = {
                     unit_ids = owned[owner],
                     to = target,
                     facing = facing,
                     attack_point = true,
                  },
               })
            end
         end
      elseif kind == A.OrderSetRallyPointToZone then
         if zone then
            hosts(function(_: number, host: number): Command
               return {
                  production = {
                     host_id = host,
                     kind = Enums.ProductionCommandKind.SetRallyPoint :: any,
                     rally_point = center(zone),
                  },
               }
            end)
         end
      elseif kind == A.OrderGroupProduceUnit or kind == A.OrderGroupCancelProduceUnit then
         if a.unit_sid == "" then
            return
         end
         local command = if kind == A.OrderGroupProduceUnit
            then Enums.ProductionCommandKind.Enqueue
            else Enums.ProductionCommandKind.Cancel
         hosts(function(owner: number, host: number): Command?
            local nation = if a.nation_id ~= ""
               then a.nation_id
               else nationOf(playerOfSlot[owner] or -1, "")
            if nation == nil or not world.defines(nation .. "/" .. a.unit_sid) then
               return nil
            end
            return {
               production = {
                  host_id = host,
                  kind = command :: any,
                  product = nation .. "/" .. a.unit_sid,
                  amount = math.max(1, value),
               },
            }
         end)
      elseif kind == A.OrderRunUpgrade then
         if a.upgrade_id == "" then
            return
         end
         hosts(function(owner: number, host: number): Command?
            local nation = if a.nation_id ~= ""
               then a.nation_id
               else nationOf(playerOfSlot[owner] or -1, "")
            if nation == nil or not world.defines(nation .. "/" .. a.upgrade_id) then
               return nil
            end
            return { research = { host_id = host, research = nation .. "/" .. a.upgrade_id } }
         end)
      elseif kind == A.GateOpen or kind == A.GateClose then
         local command = if kind == A.GateOpen
            then Enums.ProductionCommandKind.OpenGate
            else Enums.ProductionCommandKind.CloseGate
         hosts(function(_: number, host: number): Command
            return { production = { host_id = host, kind = command :: any } }
         end)
      elseif kind == A.FerryGoOutside then
         local point = if zone then center(zone) else vector.create(0, 0, 0)
         hosts(function(_: number, host: number): Command
            return {
               production = {
                  host_id = host,
                  kind = Enums.ProductionCommandKind.UnloadAll :: any,
                  rally_point = point,
               },
            }
         end)
      elseif kind == A.OrderGoInside then
         local host: string? =
            world.find({ candidates = groupIds(a.target_group_index), idle = false })[1]
         if host == nil and zone ~= nil then
            host = world.shelter(zone)
         end
         if host ~= nil then
            eachOwner(units, function(_: number, ids: { number }): Command
               return {
                  combat = {
                     unit_ids = ids,
                     kind = Enums.CombatEntityCommandKind.Board :: any,
                     target_id = assert(tonumber(host)),
                  },
               }
            end)
         end
      elseif kind == A.GroupCreateSquad then
         if a.formation_id ~= "" then
            world.squad({ units = units }, a.formation_id, a.nation_id, a.unit_sid)
         end
      elseif kind == A.PlayerEnableAi or kind == A.PlayerDisableAi then
         if state.playerAiEnabled[a.player_index + 1] ~= nil then
            state.playerAiEnabled[a.player_index + 1] = kind == A.PlayerEnableAi
         end
         if slot ~= nil then
            world.ai(slot, if kind == A.PlayerEnableAi then state.difficulty else nil)
         end
      elseif kind == A.EndgameWin or kind == A.EndgameLose then
         world.outcome(
            slotOf(if scope >= 0 then scope else primaryHuman()) or 1,
            kind == A.EndgameWin
         )
      elseif
         kind == A.OrderDoExtractFood
         or kind == A.OrderDoExtractWood
         or kind == A.OrderDoExtractStone
      then
         local at = average(units)
         if at == nil then
            return
         end
         local resource = if kind == A.OrderDoExtractFood
            then server.enums.ResourceKind.Food
            elseif kind == A.OrderDoExtractWood then server.enums.ResourceKind.Wood
            else server.enums.ResourceKind.Stone
         world.gather({ units = units }, resource, at.x, at.y)
      else
         error("No mission world effect for " .. tostring(kind))
      end
   end

   -- What a player's context may do: present and progress, never change
   -- what every player shares.
   local PRESENTATION: { [any]: boolean } = {
      [A.CameraMoveToZone] = true,
      [A.SelectionClear] = true,
      [A.SelectionAddGroup] = true,
      [A.SelectionAddUnitsInZone] = true,
      [A.DebugLog] = true,
      [A.DebugMessage] = true,
      [A.MapRevealZone] = true,
      [A.EndgameWin] = true,
      [A.EndgameLose] = true,
   }

   local execute: (actions: { Action }, trigger: number, at: number) -> ()
   local function action(a: Action, self: number, at: number)
      local kind = a.kind
      local value = amount(a.amount, a.use_counter_as_amount, a.use_counter_index)
      local exact = kind == A.NetSetFlagState
         or kind == A.NetSetCounterValue
         or kind == A.NetSetTriggerActive
         or kind == A.NetExecuteTriggerActions
      local team = kind == A.NetTeamSetFlagState
         or kind == A.NetTeamSetCounterValue
         or kind == A.NetTeamSetTriggerActive
         or kind == A.NetTeamExecuteTriggerActions
      if exact or team then
         for _, player in ipairs(recipients()) do
            if
               (exact and player ~= a.player_index)
               or (team and teamOf(player) ~= teamOf(a.player_index))
            then
               continue
            end
            inContext(player, function()
               if kind == A.NetSetFlagState or kind == A.NetTeamSetFlagState then
                  if progress.flags[a.flag_index + 1] ~= nil then
                     progress.flags[a.flag_index + 1] = a.state
                  end
               elseif kind == A.NetSetCounterValue or kind == A.NetTeamSetCounterValue then
                  if progress.counters[a.counter_index + 1] ~= nil then
                     progress.counters[a.counter_index + 1] = value
                  end
               elseif kind == A.NetSetTriggerActive or kind == A.NetTeamSetTriggerActive then
                  if progress.triggerActive[a.trigger_index + 1] ~= nil then
                     progress.triggerActive[a.trigger_index + 1], progress.triggerActiveTime[a.trigger_index + 1] =
                        a.state, 0
                  end
               else
                  local target = def.triggers[a.trigger_index + 1]
                  if target then
                     execute(target.actions, a.trigger_index, at)
                  end
               end
            end)
         end
         return
      end
      if
         scope >= 0
         and (
            kind == A.AdvancedExecuteState
            or kind == A.GroupClear
            or kind == A.GroupAddUnitsOfGroupToGroup
            or kind == A.GroupAddUnitsInZoneToGroup
            or kind == A.GroupAddUnitsOfPlayerInZoneToGroup
            or kind == A.GroupAddSpecificUnitsOfPlayerInZoneToGroup
            or kind == A.GroupAddUnitsOfGroupInZoneToGroup
            or kind == A.GroupAddUnitsOfPlayerOfGroupToGroup
            or kind == A.GroupAddIdlePeasantsToGroup
            or kind == A.GroupAddIdleMinesToGroup
         )
      then
         error("Shared mission mutation in recipient context: " .. tostring(kind))
      end
      local timer, counter, flag, objective =
         a.timer_index + 1, a.counter_index + 1, a.flag_index + 1, a.objective_index + 1
      if kind == A.TimerStart or kind == A.TimerStartCustom then
         if progress.timerStarted[timer] ~= nil then
            progress.timerStarted[timer], progress.timerFinished[timer], progress.timerStartTime[timer] =
               true, false, at
            if kind == A.TimerStartCustom then
               progress.timerDurationMs[timer] = timeMs(a.time_ms, a)
            end
         end
      elseif kind == A.TimerStop then
         if progress.timerStarted[timer] ~= nil then
            progress.timerStarted[timer], progress.timerFinished[timer] = false, false
         end
      elseif kind == A.FlagSetActive or kind == A.FlagSetNotActive then
         if progress.flags[flag] ~= nil then
            progress.flags[flag] = kind == A.FlagSetActive
         end
      elseif
         kind == A.CounterAddValue
         or kind == A.CounterRemoveValue
         or kind == A.CounterSetValue
         or kind == A.NetSetCounterSpecialValue
      then
         if progress.counters[counter] ~= nil then
            if kind == A.CounterAddValue then
               progress.counters[counter] += value
            elseif kind == A.CounterRemoveValue then
               progress.counters[counter] -= value
            elseif kind == A.CounterSetValue then
               progress.counters[counter] = value
            else
               local current = if scope >= 0 then scope else primaryHuman()
               progress.counters[counter] = if value == 0
                  then current
                  elseif value == 1 then teamOf(current)
                  elseif value == 2 then countryOf(current)
                  elseif value == 3 then playersInTeam(1)
                  elseif value == 4 then #world.seats()
                  else value
            end
         end
      elseif kind == A.ObjectiveShow or kind == A.ObjectiveHide or kind == A.ObjectiveSetDone then
         for _, target in ipairs(presentationTargets()) do
            if target.objectiveVisible[objective] ~= nil then
               if kind == A.ObjectiveShow then
                  target.objectiveVisible[objective], target.objectiveGameTime[objective] = true, at
               elseif kind == A.ObjectiveHide then
                  target.objectiveVisible[objective] = false
               else
                  target.objectiveDone[objective] = true
               end
               state.stateDirty = true
            end
         end
      elseif kind == A.QueryShow then
         open(a.query_index)
      elseif
         kind == A.AdvancedEnableTrigger
         or kind == A.AdvancedDisableTrigger
         or kind == A.AdvancedEnableThisTrigger
      then
         local index = (if kind == A.AdvancedEnableThisTrigger then self else a.trigger_index) + 1
         if progress.triggerActive[index] ~= nil then
            progress.triggerActive[index] = kind ~= A.AdvancedDisableTrigger
            progress.triggerActiveTime[index] = 0
         end
      elseif kind == A.AdvancedExecuteTriggerActions then
         local target = def.triggers[a.trigger_index + 1]
         if target then
            execute(target.actions, a.trigger_index, at)
         end
      elseif kind == A.AdvancedExecuteState then
         run(a.execute_state, a.string_register)
      elseif kind == A.GroupClear then
         if state.groups[a.group_index + 1] then
            state.groups[a.group_index + 1] = {}
         end
      elseif kind == A.GroupAddUnitsOfGroupToGroup then
         addMembers(a.target_group_index, liveGroup(a.group_index))
      elseif
         kind == A.GroupAddUnitsInZoneToGroup
         or kind == A.GroupAddUnitsOfPlayerInZoneToGroup
         or kind == A.GroupAddSpecificUnitsOfPlayerInZoneToGroup
      then
         local bounds = area(a.zone_index)
         if bounds then
            local slot = if kind == A.GroupAddUnitsInZoneToGroup
               then nil
               else slotOf(a.player_index)
            if kind ~= A.GroupAddUnitsInZoneToGroup and slot == nil then
               return
            end
            local sid = if kind == A.GroupAddSpecificUnitsOfPlayerInZoneToGroup
               then a.unit_sid
               else nil
            addMembers(
               a.group_index,
               world.find { area = bounds, slot = slot, sid = sid, idle = false }
            )
         end
      elseif kind == A.GroupAddUnitsOfGroupInZoneToGroup then
         local bounds = area(a.zone_index)
         if bounds then
            addMembers(
               a.target_group_index,
               world.find { candidates = groupIds(a.group_index), area = bounds, idle = false }
            )
         end
      elseif kind == A.GroupAddUnitsOfPlayerOfGroupToGroup then
         local slot = slotOf(a.player_index)
         if slot then
            addMembers(
               a.target_group_index,
               world.find { candidates = groupIds(a.group_index), slot = slot, idle = false }
            )
         end
      elseif kind == A.GroupAddIdlePeasantsToGroup or kind == A.GroupAddIdleMinesToGroup then
         local slot = slotOf(a.player_index)
         if slot then
            addMembers(
               a.group_index,
               world.find {
                  slot = slot,
                  idle = true,
                  usage = if kind == A.GroupAddIdlePeasantsToGroup
                     then world.enums.ObjectUsage.Peasant
                     else world.enums.ObjectUsage.Mine,
               }
            )
         end
      elseif kind == A.ObjectivePlaceMarkerInZone then
         local point = state.zoneCenter[a.zone_index + 1]
         if point then
            for _, target in ipairs(presentationTargets()) do
               target.zoneMarkers[tostring(a.zone_index) .. "," .. tostring(a.marker_kind)] =
                  { MarkerProp = a.marker_prop, Position = table.clone(point) }
            end
         end
         state.stateDirty = true
      elseif kind == A.ObjectiveAddMarkerToGroup then
         if state.groups[a.group_index + 1] then
            for _, target in ipairs(presentationTargets()) do
               target.groupMarkers[tostring(a.group_index) .. "," .. tostring(a.marker_kind)] =
                  a.marker_prop
            end
         end
         state.stateDirty = true
      elseif kind == A.ObjectiveRemoveMarkerInZone or kind == A.ObjectiveRemoveMarkerFromGroup then
         local inZone = kind == A.ObjectiveRemoveMarkerInZone
         local prefix = tostring(if inZone then a.zone_index else a.group_index) .. ","
         for _, target in ipairs(presentationTargets()) do
            local markers: { [string]: any } = if inZone
               then target.zoneMarkers
               else target.groupMarkers
            for key in pairs(markers) do
               if string.sub(key, 1, #prefix) == prefix then
                  markers[key] = nil
               end
            end
         end
         state.stateDirty = true
      elseif kind == A.AdvancedIfThenElse then
      -- The original also leaves this action without an effect.
      else
         if scope >= 0 and not PRESENTATION[kind] then
            error("World action in recipient mission context: " .. tostring(kind))
         end
         effect(a, value)
      end
   end
   execute = function(actions: { Action }, trigger: number, at: number)
      for _, a in ipairs(actions) do
         if a.active and a.kind ~= A.None and a.kind ~= A.Undefined then
            action(a, trigger, at)
         end
      end
   end

   -- Whether any of the mission's actions reloads its checkpoint.
   local function reloads(): boolean
      for _, list in ipairs { def.triggers, def.result_triggers } do
         for _, trigger in ipairs(list) do
            for _, a in ipairs(trigger.actions) do
               if a.kind == A.SaveLoad then
                  return true
               end
            end
         end
      end
      return false
   end

   local function tick(time: number, online: boolean)
      now = time
      onlineSession = online
      table.clear(issued)
      if not state.initialStateExecuted then
         state.initialStateExecuted = true
         run("Initial", "")
         -- A reload before the mission's first save of its own goes back to
         -- its beginning, not nowhere.
         if not online and reloads() then
            world.save()
         end
      end
      updateZones()
      local function stepContext()
         for i, started in ipairs(progress.timerStarted) do
            if
               started
               and not progress.timerFinished[i]
               and (now - progress.timerStartTime[i]) * 1000 >= progress.timerDurationMs[i]
            then
               progress.timerFinished[i] = true
            end
         end
         for i, trigger in ipairs(def.triggers) do
            if not progress.triggerActive[i] then
               continue
            end
            if progress.triggerActiveTime[i] <= 0 then
               progress.triggerActiveTime[i] = now
            end
            if not hasCondition(trigger, online) or not conditions(trigger, i - 1, now, online) then
               continue
            end
            progress.triggerActive[i], progress.triggerActiveTime[i] = false, 0
            execute(trigger.actions, i - 1, now)
            if not online and state.openDialogs["-1"] ~= nil then
               break
            end
         end
      end
      inContext(-1, stepContext)
      if def.is_battle then
         for _, player in ipairs(recipients()) do
            inContext(player, stepContext)
         end
      end
      if state.stateDirty then
         publish()
      end
   end

   local function replyInContext(
      queryIndex: number,
      resultIndex: number,
      time: number,
      online: boolean
   )
      onlineSession, now = online, time
      local key = tostring(scope)
      if state.openDialogs[key] ~= queryIndex then
         return
      end
      local query, result = def.queries[queryIndex + 1], def.results[resultIndex + 1]
      if not query then
         return
      end
      if resultIndex == -1 and #query.result_indices == 0 then
         state.openDialogs[key] = nil
         pause()
         close()
         return
      end
      if not result or not table.find(allowedResults(queryIndex, now, online), resultIndex) then
         -- The refused reply's dialog stays, answerable again.
         show(queryIndex, -1)
         return
      end
      progress.resultExecuteCount[resultIndex + 1] += 1
      state.openDialogs[key] = nil
      if def.queries[result.next_query_index + 1] then
         open(result.next_query_index)
      else
         pause()
         close()
      end
      local trigger = def.result_triggers[result.result_trigger_index + 1]
      if trigger then
         execute(trigger.actions, -1, now)
      end
      publish()
   end

   local function reply(slot: number, query: number, result: number, at: number, online: boolean)
      local player = playerOfSlot[slot] or -1
      if def.is_battle and not state.recipients[tostring(player)] then
         return
      end
      local recipient = if def.is_battle and state.openDialogs[tostring(player)] == query
         then player
         else -1
      inContext(recipient, function()
         replyInContext(query, result, at, online)
      end)
   end

   local function save(): State
      state.scriptGlobals = custom.save()
      return state
   end
   local function load(saved: State)
      assert(saved.version == 3, "Unsupported mission state version")
      state = saved
      progress, scope = state.authority, -1
      custom.load(state.scriptGlobals)
   end
   local function joined(peer: number, slot: number)
      local player = playerOfSlot[slot]
      -- A spectator is sent no dialog: it answers none, and its client shows none.
      if player ~= nil then
         local own = state.openDialogs[tostring(player)]
         local query = own or state.openDialogs["-1"]
         if query ~= nil then
            inContext(if own ~= nil then player else -1, function()
               show(query, peer)
            end)
         end
      end
      publish()
   end
   local function syncWorld(online: boolean)
      onlineSession = online
      world.reset_reveals()
      for _, revealed in pairs(state.revealedZones) do
         reveal(revealed.area, revealed.player)
      end
      state.stateDirty = true
      pause()
   end
   local function syncAi()
      if def.is_battle then
         return
      end
      local enabled: { number } = {}
      for i, entry in ipairs(def.players) do
         if entry.slot ~= 0 and state.playerAiEnabled[i] then
            enabled[#enabled + 1] = entry.slot
         end
      end
      world.ai_seats { slots = enabled, difficulty = state.difficulty }
   end
   return {
      tick = tick,
      reply = reply,
      save = save,
      load = load,
      joined = joined,
      sync_world = syncWorld,
      sync_ai = syncAi,
      trigger_active = function(index: number): boolean
         return state.authority.triggerActive[index + 1] == true
      end,
   }
end
