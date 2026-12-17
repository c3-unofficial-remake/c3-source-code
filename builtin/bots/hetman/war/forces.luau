--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The forces: which soldiers each has, and what each is sent to do. New
-- squads and soldiers join the force the plan's shares say; a squad moves
-- between forces whole. Each force is matched to a goal by priority: the
-- guard to threats on own ground, the main army to threats the guard
-- cannot hold, then to the best target it can beat, and with none to a
-- camp forward of the town. No force stands without a reason.
local vec = require "@lib/vec"
local Usage = require("@lib/enums").ObjectUsage
local world = require "@pkg/world"
type Point = world.Point
type Entity = world.Entity
local units = require "@pkg/units"
local sight = require "@pkg/war/sight"
local picture = require "@pkg/war/picture"
type Target = sight.Target
type Threat = sight.Threat
local strategy = require "@pkg/war/strategy"
local squads = require "@pkg/war/squads"
local force = require "@pkg/war/force"
type Force = force.Force
type Job = force.Job
type Goal = force.Goal
local layout = require "@pkg/war/layout"
local intel = require "@pkg/war/intel"
local landing = require "@pkg/war/landing"
local fleet = require "@pkg/naval/fleet"
local head = require "@pkg/strategy/head"
local siege = require "@pkg/war/siege"
local relief = require "@pkg/war/relief"
local searaid = require "@pkg/war/searaid"
local memory = require "@pkg/strategy/memory"
type Plan = memory.Plan
local fire = require "@pkg/war/fire"
local scars = require "@pkg/war/scars"
local walls = require "@pkg/economy/walls"
local breach = require "@pkg/war/breach"
local levels = require "@pkg/levels"
local switch = require "@pkg/switch"

local forces = {
   list = {} :: { Force },
   by_job = {} :: { [string]: Force },
   -- Where the whole army meets an enemy mass coming at the town, while it does.
   defence = nil :: Point?,
}

type Mission = {
   goal: Goal?,
   rally: Point,
   state: force.State,
   since: number,
   why: string,
   engaged_with: number,
   retreat: switch.Switch?,
   back_from: Point?,
   back_reach: number,
   back_odds: number,
   staged: string?,
}
export type SavedForce = {
   id: number,
   job: Job,
   squads: { number },
   loose: { number },
   mission: Mission?,
}
export type Saved = { crossing: landing.Saved?, forces: { SavedForce }, next_id: number }

local TASK = "force"
-- Below Hetman's posts (war/posts), which take the soldiers they station
-- from whoever holds them, as they do in Hetman.
local RANK: "economy" = "economy"
-- How far towards the nearest enemy the guard's post and the main army's
-- rally stand from home; how far from home the guard may follow a fight;
-- the odds at which the guard takes on a threat alone.
local GUARD_AHEAD = 10
local RALLY_AHEAD = 30
local LEASH = 60
local GUARD_ODDS = 1.2
-- Where the main army camps between home and the nearest enemy, by stance.
local CAMP: { [string]: number } = { prepare = 0.15, build = 0.1, press = 0.2, attack = 0.3 }
-- A target's priority falls by half every so far it lies; a held target is
-- dropped for one this much better; each target's random factor holds for
-- so many seconds.
local HALF_DISTANCE = 150
local SWITCH_GAIN = 1.5
-- A target the main army goes for is kept while the army holds this share
-- of the odds it set out at, and at least so long while it is not seen:
-- a group's defence read anew each think, and the group seen and unseen,
-- sent the army at it and back to its camp every few seconds.
local HELD_ODDS = 0.75
local JITTER_SECONDS = 120
-- The weight of each kind of target before and after the given minute.
local LATE_MINUTE = 25
local EARLY: { [string]: number } =
   { center = 0.8, port = 1, mine = 1.4, peasants = 1.5, lines = 1, building = 0.5, group = 1 }
local LATE: { [string]: number } =
   { center = 1.3, port = 1.2, mine = 1, peasants = 1, lines = 1.2, building = 0.8, group = 1 }
-- Moves of one squad between the guard and the main army happen at most
-- this often.
local BALANCE_SECONDS = 20
-- New soldiers wait in the reserve at the main army's rally while the army
-- is further than this from it, and merge into it this near. The reserve
-- joins it as one block once it holds this many foot or this many horse,
-- or its first has waited so long: players send new men on in blocks of
-- forty to sixty foot or thirty horse, half a minute to a minute after
-- they are made, never one by one.
local REJOIN = 40
local BLOCK_FOOT = 40
local BLOCK_HORSE = 25
local BLOCK_SECONDS = 60
local OUTGROWN = 0.5
-- Since when the reserve has held anyone.
local gathering_since: number? = nil
local DROP_SECONDS = 180
-- The main army camps no nearer than this to a known enemy group of half
-- its strength or more.
local CAMP_GAP = 85
local SCOUTS = 2
local SCOUTS_FROM = 2
-- A scout looks again at a place it has not seen for so long.
local SCOUT_SECONDS = 180
-- The odds a landing force wants over a target's defence, and the force
-- ashore that goes for the enemy's town when no target is known.
local ASHORE_ODDS = 0.7
-- A garrison under these odds against an enemy that landed on its island
-- calls the next wave there.
local GARRISON_ODDS = 1.5
local ASHORE_ASSAULT = 300
-- A force ashore of a raid's size, not a wave's, rides round the enemy's
-- town this far out, a step of so many radians so often.
local PROWL_MOST = 90
local PROWL_RING = 70
local PROWL_STEP = 0.6
local PROWL_SECONDS = 25

-- An enemy mass of this share of the own army, and this least, seen with
-- this confidence within this far of home, is met by the whole army when
-- it closes on home at this share of its distance a second, or is this
-- near already; the army stands this far out from home towards it, and
-- stays there so many seconds after the mass was last seen coming.
local MASS_SHARE = 0.4
local MASS_LEAST = 200
local MASS_CONFIDENCE = 0.6
local MASS_WATCH = 180
local MASS_CLOSING = 0.002
local MASS_NEAR = 110
local DEFENCE_AHEAD = 30
local DEFENCE_HOLD = 40
local defended_at = -math.huge

-- A reserve sent separately must leave the bulk of the field army free.
local RELIEF_SHARE = 0.22
local relief_goal: Goal?
local helping = 0

-- In the last of peace the main army walks to a point this share of the
-- way to the enemy's town, setting out when the walk there, at this share
-- of its slowest soldier's speed, plus this margin in seconds, fills what
-- is left of peace.
local PEACE_STAGE = 0.7
local MARCH_PACE = 1.0
local PEACE_MARGIN = 20
-- For so many seconds after peace targets are weighed by their distance from the army alone.
local PEACE_STRIKE = 90
local peace_walk: number? = nil

-- An enemy on the army's landmass whose army is estimated at under this
-- share of the main army's is beaten: the army finishes it, its nearest
-- known target first and else its town, before it takes on anything else.
-- Left standing, it rebuilt while the army chased groups across the map.
-- A main army under the least is no army to finish a town with. The enemy
-- being finished stays so until its estimate passes the keep share: the
-- estimate moves as its men are seen, and the army went back and forth.
local BEATEN_SHARE = 0.25
local KEEP_SHARE = 0.5
-- The army keeps at an enemy it set out to finish at least so long, while
-- that enemy stands and was not searched out.
local FINISH: switch.Timing = { least_on = 60 }
local hunting = switch.new()
-- An army that reached a beaten enemy's start this near and found nothing
-- of it to take leaves it for the dropped time: what is left stands elsewhere.
local FINISH_LEAST = 300
local FINISH_ARRIVED = 30
local finishing = 0
local searched: { [number]: number } = {}

local next_id = 1
local looked_at: { [string]: number } = {}
local jitter: { [string]: { value: number, at: number } } = {}
local balanced = -math.huge

local function nearest_enemy_start(): Point?
   local best: Point?, least = nil, math.huge
   for _, start in world.enemy_starts do
      local far = world.distance(world.home, start)
      if far < least then
         best, least = start, far
      end
   end
   return best
end

local function ahead(distance: number): Point
   local enemy = nearest_enemy_start()
   local home = world.home
   if enemy == nil then
      return world.ground(home)
   end
   local facing = layout.toward(home, enemy)
   return world.ground { x = home.x + facing.x * distance, z = home.z + facing.z * distance }
end

-- Taken islands: the landmasses off home where an enemy started and every
-- enemy who started there is out, by landmass, with a start there. Each is
-- held by a garrison of the home guard's size; the rest of the men there
-- ship to the next enemy or home (landing.ship).
local taken: { [number]: Point } = {}
local function taken_islands(home_land: number): { [number]: Point }
   local found: { [number]: Point } = {}
   for index, start in world.enemy_starts do
      local land = world.landmass(start)
      if land > 0 and land ~= home_land and world.playing[world.enemy_slots[index]] == false then
         found[land] = found[land] or start
      end
   end
   for index, start in world.enemy_starts do
      if world.playing[world.enemy_slots[index]] ~= false then
         found[world.landmass(start)] = nil
      end
   end
   return found
end

local function garrison_for(land: number): Force
   for _, f in forces.list do
      if f.job == "garrison" and world.landmass(f.rally) == land then
         return f
      end
   end
   local made = force.new(next_id, "garrison", world.ground(taken[land], land))
   next_id += 1
   forces.list[#forces.list + 1] = made
   return made
end

local function ensure(job: Job): Force
   local found = forces.by_job[job]
   if found then
      return found
   end
   local made = force.new(next_id, job, world.ground(world.home))
   next_id += 1
   forces.list[#forces.list + 1] = made
   forces.by_job[job] = made
   return made
end

-- New squads and loose soldiers join a force.
local function assign(
   guard: Force,
   main: Force,
   reserve: Force,
   riders: Force,
   scouts: Force,
   ashore: Force,
   revealed: boolean
)
   local by_squad: { [number]: Force } = {}
   local by_unit: { [number]: Force } = {}
   for _, f in forces.list do
      for squad in f.squads do
         by_squad[squad] = f
      end
      for id in f.loose do
         by_unit[id] = f
      end
   end
   local wanted = math.max(strategy.guard_least, strategy.guard_share * sight.own)
   local guard_strength = guard.strength
   local field = if main.count == 0 or world.distance(main.center, main.rally) <= REJOIN
      then main
      else reserve
   -- While a block walks to the army the newly made wait where they were
   -- made, to gather into the next block, not to trail it one by one.
   local reserve_goal = reserve.goal
   local held_back = field == reserve
      and reserve.count > 0
      and reserve_goal ~= nil
      and reserve_goal.key == "join"
   local home_land = world.landmass(world.home)
   -- Only an enemy's landmass or the landing's own counts as landed on: a
   -- coarse cell by the shore reads as water, and a pocket walled in by
   -- buildings as a landmass of its own, while both stand at home.
   local landed_on: { [number]: boolean } = {}
   for _, start in world.enemy_starts do
      landed_on[world.landmass(start)] = true
   end
   if landing.there then
      landed_on[landing.there.landmass] = true
   end
   landed_on[home_land] = nil
   taken = taken_islands(home_land)
   for land in taken do
      landed_on[land] = nil
   end
   local any_landed = next(landed_on) ~= nil
   local function join(into: Force, unit: Entity)
      local squad = unit.squad_id
      if squad ~= 0 then
         local was = by_squad[squad]
         if was ~= into then
            if was then
               was.squads[squad] = nil
            end
            into.squads[squad] = true
            by_squad[squad] = into
         end
      else
         local was = by_unit[unit.id]
         if was ~= into then
            if was then
               was.loose[unit.id] = nil
            end
            units.claim(TASK, RANK, unit.id)
            into.loose[unit.id] = true
            by_unit[unit.id] = into
         end
      end
   end
   local function place(unit: Entity)
      local squad = unit.squad_id
      local land = world.landmass(unit)
      local member = (squad ~= 0 and by_squad[squad]) or by_unit[unit.id]
      local island = if member and (member.job == "garrison" or member.job == "transit")
         then world.landmass(member.rally)
         else nil
      -- The party shipping from a taken island stays one, aboard too.
      if member and member.job == "transit" and (land == island or not unit.can_receive_orders) then
         return
      end
      -- A taken island's men are its garrison.
      if taken[land] then
         join(garrison_for(land), unit)
         return
      end
      -- Men who left their island (shipped, landed) are free again.
      if member and island then
         if squad ~= 0 then
            member.squads[squad] = nil
            by_squad[squad] = nil
         else
            member.loose[unit.id] = nil
            by_unit[unit.id] = nil
            units.release(unit.id)
         end
      end
      -- Whatever stands on another landmass landed there and fights there.
      if any_landed and landed_on[land] then
         join(ashore, unit)
         return
      end
      if squad ~= 0 then
         if by_squad[squad] then
            -- A unit that joined a squad leaves the loose ranks.
            local was = by_unit[unit.id]
            if was then
               was.loose[unit.id] = nil
               units.release(unit.id)
            end
            return
         end
         -- A squad storming guns goes back to its force when the storm ends.
         if units.owner(unit.id) == fire.TASK then
            return
         end
         -- Only what stands near home fills the guard: one far off (back
         -- from a post or a detachment) would pull the guard out to it.
         local into = if guard_strength < wanted and world.distance(unit, world.home) <= LEASH
            then guard
            else field
         if into == reserve and held_back then
            return
         end
         into.squads[squad] = true
         by_squad[squad] = into
         if into == guard then
            guard_strength += 10 * 36
         end
         local was = by_unit[unit.id]
         if was then
            was.loose[unit.id] = nil
         end
         units.release(unit.id)
         return
      end
      if by_unit[unit.id] or squads.waits(unit.id) then
         return
      end
      if not units.claim(TASK, RANK, unit.id) then
         return
      end
      local fact = world.fact(unit)
      -- Loose horse rides as the riders and scouts first, then with the main
      -- army; loose foot fills the guard first, but for the grenadiers: the
      -- field army opens walls with them, and the guard kept them all.
      local into = if fact
            and not fact.mounted
            and not fact.artillery
            and fact.usage ~= Usage.Grenadier
            and guard_strength < wanted
            and world.distance(unit, world.home) <= LEASH
         then guard
         else field
      if fact and fact.mounted then
         local need_scout = not revealed
            and (
               (scouts.count == 0 and riders.count >= 1)
               or (riders.count >= SCOUTS_FROM and scouts.count < SCOUTS)
            )
         if need_scout then
            into = scouts
            scouts.count += 1
         elseif riders.count < strategy.riders then
            into = riders
            riders.count += 1
         end
      end
      if into == reserve and held_back then
         units.release(unit.id)
         return
      end
      into.loose[unit.id] = true
      by_unit[unit.id] = into
      if into == guard and fact then
         guard_strength += 10
      end
   end
   for _, unit in world.soldiers do
      place(unit)
   end
   for _, gun in world.guns do
      place(gun)
   end
end

-- One squad at a time between the guard and the main army, towards the
-- guard's share.
local function balance(guard: Force, main: Force)
   if world.seconds - balanced < BALANCE_SECONDS then
      return
   end
   local wanted = math.max(strategy.guard_least, strategy.guard_share * sight.own)
   -- The newest squad moves: the highest id is the last formed.
   local function newest(from: Force): number?
      local best: number?
      for squad in from.squads do
         if best == nil or squad > best then
            best = squad
         end
      end
      return best
   end
   if guard.strength > wanted * 1.5 and guard.state ~= "engage" then
      local squad = newest(guard)
      local count = 0
      for _ in guard.squads do
         count += 1
      end
      if squad and count > 1 then
         guard.squads[squad] = nil
         main.squads[squad] = true
         balanced = world.seconds
      end
   elseif
      guard.strength < wanted * 0.5
      and forces.defence == nil
      and main.state == "hold"
      and world.distance(main.center, world.home) < LEASH
   then
      local squad = newest(main)
      if squad then
         main.squads[squad] = nil
         guard.squads[squad] = true
         balanced = world.seconds
      end
   end
end

-- While the main army sieges, its horse rides with the riders up to this
-- share of the two together: the enemy's peasants at its mines and fields
-- rebuild the town the siege brings down. They go back when it ends.
local RAID_SHARE = 0.15
local lent: { [number]: boolean } = {}
local lent_squads: { [number]: boolean } = {}
local function raiders(main: Force, riders: Force)
   local goal = main.goal
   local secondary = relief.call ~= nil
      and main.strength > 0
      and main.state ~= "engage"
      and picture.intruding == 0
   if
      goal == nil
      or (not secondary and string.sub(goal.key, 1, 6) ~= "siege:")
      or main.state == "retreat"
      or main.held_back.on
   then
      for squad in lent_squads do
         if riders.squads[squad] then
            riders.squads[squad] = nil
            main.squads[squad] = true
         end
      end
      table.clear(lent_squads)
      for id in lent do
         if riders.loose[id] then
            riders.loose[id] = nil
            main.loose[id] = true
         end
      end
      table.clear(lent)
      return
   end
   local share = if secondary then math.min(0.1, RAID_SHARE) else RAID_SHARE
   local wanted = share * (main.count + riders.count) - riders.count
   if wanted <= 0 then
      return
   end
   -- Squads go whole and all horse; each counts its members.
   type Lent = { mounted: boolean, count: number }
   local horse: { [number]: Lent } = {}
   for _, unit in main.units do
      local fact = world.fact(unit)
      local mounted = fact ~= nil and fact.mounted
      local squad = unit.squad_id
      if squad == 0 then
         if mounted and main.loose[unit.id] and wanted > 0 then
            wanted -= 1
            main.loose[unit.id] = nil
            riders.loose[unit.id] = true
            lent[unit.id] = true
         end
      elseif main.squads[squad] then
         local one: Lent = horse[squad] or { mounted = true, count = 0 }
         one.mounted = one.mounted and mounted
         one.count += 1
         horse[squad] = one
      end
   end
   for squad, one in horse do
      if one.mounted and wanted >= one.count then
         main.squads[squad] = nil
         riders.squads[squad] = true
         lent_squads[squad] = true
         wanted -= one.count
      end
   end
end

-- The reserve: new soldiers gather at the rally and join the main army as
-- one body, never one squad at a time across the map.
-- The reserve's squads and loose soldiers join the main army.
local function merge_reserve(main: Force, reserve: Force)
   for squad in reserve.squads do
      main.squads[squad] = true
   end
   for id in reserve.loose do
      main.loose[id] = true
   end
   table.clear(reserve.squads)
   table.clear(reserve.loose)
end

local function reinforce(main: Force, reserve: Force)
   -- Before the count: a reserve whose every man storms guns still drives
   -- the storm and ends it.
   local under = fire.directive(reserve)
   if reserve.count == 0 then
      gathering_since = nil
      force.aim(reserve, nil)
      return
   end
   if under then
      force.aim(reserve, under)
      return
   end
   if relief_goal and reserve.state ~= "retreat" and not reserve.held_back.on then
      force.aim(reserve, relief_goal)
      return
   end
   -- A reserve that outgrew half the army is the army: the main army falls
   -- back on it rather than fight with the smaller half.
   if
      main.count == 0
      or world.distance(reserve.center, main.center) <= REJOIN
      or reserve.strength >= main.strength * OUTGROWN
   then
      merge_reserve(main, reserve)
      gathering_since = nil
      return
   end
   local since = gathering_since or world.seconds
   gathering_since = since
   local goal = reserve.goal
   local joining = goal ~= nil and goal.key == "join"
   if not joining then
      local foot, horse = 0, 0
      for _, unit in reserve.units do
         local fact = world.fact(unit)
         if fact and fact.mounted then
            horse += 1
         else
            foot += 1
         end
      end
      -- An army in the guns' fire is not joined there: the block waits.
      local main_goal = main.goal
      local under_fire = main_goal ~= nil and string.sub(main_goal.key, 1, 5) == "fire:"
         or fire.covered(main.center, 0)
      local waited = world.seconds - since
      joining = main.state ~= "retreat"
         and not under_fire
         and (foot >= BLOCK_FOOT or horse >= BLOCK_HORSE or waited >= BLOCK_SECONDS)
      if joining then
         c3.report("reinforce", {
            foot = foot,
            horse = horse,
            waited = math.round(waited),
            strength = math.round(reserve.strength),
            x = math.round(reserve.center.x),
            z = math.round(reserve.center.z),
         })
      end
   end
   if joining and main.state ~= "retreat" then
      force.aim(reserve, {
         kind = "hold",
         key = "join",
         x = main.center.x,
         z = main.center.z,
         why = "joining the main army",
      })
   else
      force.aim(reserve, {
         kind = "hold",
         key = "rally",
         x = main.rally.x,
         z = main.rally.z,
         why = "waiting for more",
      })
   end
end

local function weight(target: Target, f: Force): number
   local held = jitter[target.key]
   if held == nil or world.seconds - held.at >= JITTER_SECONDS then
      held = { value = 0.75 + 0.5 * math.random(), at = world.seconds }
      jitter[target.key] = held
   end
   local stage = if world.minutes >= LATE_MINUTE then LATE else EARLY
   -- Just after peace the army stands where it walked to: what is near it counts.
   local from_main = if strategy.peace_end > 0
         and world.seconds - strategy.peace_end < PEACE_STRIKE
      then 1
      else 0.4
   -- Troops ashore weigh a target from where they stand, not from home
   -- across the water.
   local far = if f.job ~= "main"
      then world.distance(f.center, target)
      else world.distance(world.home, target) * (1 - from_main) + world.distance(
         f.center,
         target
      ) * from_main
   return target.value * (stage[target.kind] or 1) * held.value * 0.5 ^ (far / HALF_DISTANCE)
end

-- Whether the failure memory skips a target for a force bringing the plan,
-- and the share of its worth left to it.
local function remembered(f: Force, target: Target, plan: Plan): (boolean, number)
   local family: memory.Family = memory.family_of(f.job)
   local penalty, skip = memory.penalty(target, family, plan, target.key)
   if skip then
      if skip ~= "held off" then
         memory.skip(f.job, family, target.kind, target, plan, penalty, skip)
      end
      return true, 0
   end
   return false, 1 - penalty
end

-- Logs the force's attack at a target as its operation (strategy/memory),
-- kept while the force is sent at it again each think. A force of nobody
-- attempts nothing.
local function intend(
   f: Force,
   key: string,
   kind: string,
   at: Point,
   plan: Plan,
   target: number?,
   owner: number?
)
   if f.count == 0 then
      return
   end
   memory.open {
      job = f.job :: string,
      key = key,
      family = memory.family_of(f.job),
      kind = kind,
      x = at.x,
      z = at.z,
      target = target,
      owner = owner,
      plan = plan,
      judge = "memory",
   }
end

local function launch(f: Force, goal: Goal, defence: number)
   local op = memory.ops[f.job]
   if not op or f.count == 0 or f.strength <= 0 or op.launched then
      return
   end
   op.launched = true
   f.launched = world.seconds
   c3.report(if f.job == "riders" then "raid" else "attack", {
      force = f.id,
      job = f.job,
      op = op.id,
      owner = op.owner,
      phase = "assigned",
      target = goal.why,
      x = goal.x,
      z = goal.z,
      strength = f.strength,
      defence = defence,
      riders = if f.job == "riders" then f.count else 0,
      stance = strategy.stance,
   })
end

-- The best target the main army can beat at the stance's odds, keeping the
-- one it has unless another is clearly better.
local function pick_target(
   main: Force,
   land: number,
   wanted: number,
   anywhere: boolean,
   plan: Plan
): (Target?, number)
   local best: Target?, most = nil, 0
   local held: Target?, held_weight = nil, 0
   local current = main.goal
   for _, target in sight.targets do
      if target.landmass ~= land then
         continue
      end
      -- Only an attack goes into the enemy's half; otherwise the army
      -- strikes enemy groups that come onto its own.
      if
         not anywhere
         and strategy.stance ~= "attack"
         and (target.kind ~= "group" or not intel.home_half(target))
      then
         continue
      end
      local is_held = current ~= nil and current.key == target.key
      if main.strength < target.defence * wanted * (if is_held then HELD_ODDS else 1) then
         continue
      end
      local skipped, left = remembered(main, target, plan)
      if skipped then
         continue
      end
      local value = weight(target, main) * left
      if is_held then
         held, held_weight = target, value
      end
      if value > most then
         best, most = target, value
      end
   end
   if held and most < held_weight * SWITCH_GAIN then
      return held, held_weight
   end
   return best, most
end

-- The landing force fights on the landmass it stands on: the best target
-- it can beat there, else it holds where it landed.
local function fight_ashore(ashore: Force)
   landing.judge()
   -- Before the count, as for the reserve.
   local under = fire.directive(ashore)
   if ashore.count == 0 then
      -- The first men can fall before the next count while the rest
      -- are still disembarking. Keep covering the shore between loads.
      fleet.beach = if landing.phase == "sail" and landing.unloaded_at >= landing.since
         then landing.there
         else nil
      -- With nobody left ashore the raid's beach is no rally.
      if world.seconds - searaid.landed_at > searaid.FORM_SECONDS then
         searaid.beach = nil
      end
      force.aim(ashore, nil)
      return
   end
   fleet.beach = { x = ashore.center.x, z = ashore.center.z }
   if under then
      head.preempt "landing"
      force.aim(ashore, under)
      return
   end
   -- The middle of troops ashore can fall in the water between them.
   local there = landing.there
   local land = if there then there.landmass else world.landmass(ashore.center)
   -- Troops ashore fall back to where they landed, not to home across the
   -- water: a retreat to home stood at the shore until the enemy came.
   local beach = searaid.beach or there
   if beach then
      ashore.rally = { x = beach.x, z = beach.z }
   end
   -- A party coming off its ferry forms on the beach before it weighs a
   -- fight: the first few ashore read as outnumbered and fell back alone.
   if searaid.beach and world.seconds - searaid.landed_at < searaid.FORM_SECONDS then
      force.aim(ashore, {
         kind = "hold",
         key = "ashore:form",
         x = searaid.beach.x,
         z = searaid.beach.z,
         why = "ashore: forming",
      })
      return
   end
   -- A wave of the army the same, while its ferries unload.
   if there and world.seconds - landing.unloaded_at < searaid.FORM_SECONDS then
      force.aim(
         ashore,
         { kind = "hold", key = "ashore:form", x = there.x, z = there.z, why = "ashore: forming" }
      )
      return
   end
   local directive, replan = head.directive(ashore, land)
   if directive then
      force.aim(ashore, directive)
      return
   end
   if not replan then
      force.aim(ashore, {
         kind = "hold",
         key = "beachhead",
         x = ashore.rally.x,
         z = ashore.rally.z,
         why = "holding the beachhead",
      })
      return
   end
   -- Troops put ashore are committed: they take what the odds of a
   -- landing allow, and with nothing known they go for the enemy's town.
   local plan = memory.plan(ashore)
   local target = pick_target(ashore, land, ASHORE_ODDS, true, plan)
   if target then
      intend(ashore, target.key, target.kind, target, plan, target.id, target.owner)
      force.aim(ashore, {
         kind = "attack",
         key = target.key,
         x = target.x,
         z = target.z,
         target = target.id,
         why = "ashore: " .. target.kind,
      })
      return
   end
   if ashore.count >= ASHORE_ASSAULT then
      local town: Point?, least = nil, math.huge
      for index, start in world.enemy_starts do
         local far = world.distance(start, ashore.center)
         if
            world.landmass(start) ~= world.landmass(world.home)
            and world.playing[world.enemy_slots[index]] ~= false
            and far < least
         then
            town, least = start, far
         end
      end
      local skip: string? = nil
      if town then
         skip = select(2, memory.penalty(town, "assault", plan, "town"))
      end
      if town and skip == nil then
         intend(ashore, "town", "town", town, plan)
         force.aim(
            ashore,
            { kind = "attack", key = "town", x = town.x, z = town.z, why = "ashore: the town" }
         )
         return
      end
   end
   -- A raiding party, too small for the town, rides round it at its
   -- fields and mines, where the peasants work, and takes them when it
   -- sees them; a wave of the army holds its beachhead for the next.
   local town: Point?, nearest = nil, math.huge
   -- The nearest start of an enemy: a cell by the shore may read as a
   -- landmass of its own.
   for index, start in world.enemy_starts do
      local far = world.distance(start, ashore.center)
      if world.playing[world.enemy_slots[index]] ~= false and far < nearest then
         town, nearest = start, far
      end
   end
   if town and searaid.beach and ashore.count <= PROWL_MOST then
      local turn = math.floor(world.seconds / PROWL_SECONDS) * PROWL_STEP
         + math.atan2(ashore.center.z - town.z, ashore.center.x - town.x)
      local ring = world.ground(
         { x = town.x + math.cos(turn) * PROWL_RING, z = town.z + math.sin(turn) * PROWL_RING },
         land
      )
      force.aim(ashore, {
         kind = "attack",
         key = "ashore:prowl",
         x = ring.x,
         z = ring.z,
         why = "ashore: looking for prey",
      })
      return
   end
   local at = there or ashore.center
   ashore.rally = { x = at.x, z = at.z }
   force.aim(
      ashore,
      { kind = "hold", key = "beachhead", x = at.x, z = at.z, why = "holding the beachhead" }
   )
end

-- A garrison's men past the home guard's size, and where they gather.
type Spare = { g: Force, land: number, spare: number, at: Point }
-- The island whose men were last split off to ship.
local shipped_from = 0

-- Each taken island's garrison fights what of the enemy it can beat
-- there, else holds where the enemy's town stood. While the island is
-- quiet and the ferries are free for it, what passes the home guard's size
-- is the transit party, which walks to the island's shore and is shipped
-- on (landing.ship). One island ships at a time. A garrison outmatched by
-- an enemy who landed there calls the next wave to its island.
local function hold_islands(transit: Force)
   local wanted = math.max(strategy.guard_least, strategy.guard_share * sight.own)
   local contested: landing.Contested? = nil
   local spares: { Spare } = {}
   local index = 1
   while index <= #forces.list do
      local g = forces.list[index]
      index += 1
      if g.job ~= "garrison" then
         continue
      end
      local land = world.landmass(g.rally)
      local start = taken[land]
      if start == nil then
         if g.count == 0 and next(g.squads) == nil and next(g.loose) == nil then
            index -= 1
            table.remove(forces.list, index)
         end
         continue
      end
      -- The strongest enemy group that landed there; it calls for help even
      -- once it beat the garrison.
      local threat: Target?, most = nil, 0
      for _, target in sight.targets do
         if target.kind == "group" and target.landmass == land and target.defence > most then
            threat, most = target, target.defence
         end
      end
      if threat and g.strength < most * GARRISON_ODDS and contested == nil then
         contested = { land = land, x = threat.x, z = threat.z }
      end
      if g.count == 0 then
         force.aim(g, nil)
         continue
      end
      local under = fire.directive(g)
      if under then
         force.aim(g, under)
         continue
      end
      local plan = memory.plan(g)
      local target = pick_target(g, land, ASHORE_ODDS, true, plan)
      if target then
         intend(g, target.key, target.kind, target, plan, target.id, target.owner)
         force.aim(g, {
            kind = "attack",
            key = target.key,
            x = target.x,
            z = target.z,
            target = target.id,
            why = "garrison: " .. target.kind,
         })
         continue
      end
      local at = world.ground(start, land)
      force.aim(
         g,
         { kind = "hold", key = "garrison", x = at.x, z = at.z, why = "holding a taken island" }
      )
      local spare = if g.strength > 0 and threat == nil
         then math.floor(g.count * (g.strength - wanted) / g.strength)
         else 0
      if spare >= landing.PARTY_LEAST and landing.free_for(land) then
         spares[#spares + 1] = { g = g, land = land, spare = spare, at = at }
      end
   end
   -- One island ships at a time, the one that shipped last after the others.
   local chosen: Spare? = nil
   if transit.count == 0 then
      for _, each in spares do
         if chosen == nil or chosen.land == shipped_from and each.land ~= shipped_from then
            chosen = each
         end
      end
   end
   if chosen then
      local g, spare = chosen.g, chosen.spare
      shipped_from = chosen.land
      -- The newest squads go first, then loose men.
      local order: { number } = {}
      for squad in g.squads do
         order[#order + 1] = squad
      end
      table.sort(order, function(a: number, b: number): boolean
         return a > b
      end)
      local per_squad: { [number]: number } = {}
      local loose_ids: { number } = {}
      for _, unit in g.units do
         if unit.squad_id ~= 0 then
            per_squad[unit.squad_id] = (per_squad[unit.squad_id] or 0) + 1
         elseif g.loose[unit.id] then
            loose_ids[#loose_ids + 1] = unit.id
         end
      end
      local moved = 0
      for _, squad in order do
         local size = per_squad[squad] or 0
         if moved + size > spare then
            continue
         end
         g.squads[squad] = nil
         transit.squads[squad] = true
         moved += size
      end
      for _, id in loose_ids do
         if moved >= spare then
            break
         end
         g.loose[id] = nil
         transit.loose[id] = true
         moved += 1
      end
      transit.rally = chosen.at
   end
   landing.contested = contested
   -- The party, or a crossing of its still under way.
   local from = landing.from
   if transit.count == 0 and from == nil then
      return
   end
   local land = from or world.landmass(transit.rally)
   local party: { Entity } = {}
   for _, unit in transit.units do
      if unit.can_receive_orders and world.landmass(unit) == land then
         party[#party + 1] = unit
      end
   end
   local shore = landing.ship(party, land, transit.rally)
   if shore then
      force.aim(transit, {
         kind = "hold",
         key = "embark",
         x = shore.x,
         z = shore.z,
         why = "boarding off a taken island",
      })
      return
   end
   -- No crossing for it: the party is its island's garrison again.
   if landing.from == nil and taken[land] then
      local g = garrison_for(land)
      for squad in transit.squads do
         g.squads[squad] = true
      end
      for id in transit.loose do
         g.loose[id] = true
      end
      table.clear(transit.squads)
      table.clear(transit.loose)
   end
   force.aim(transit, nil)
end

-- The riders: the best economy target their strength takes at long odds,
-- on their landmass; with none they wait at the main army's rally, and a
-- raid at home is theirs too.
-- Why the plan holds a force only to pace its looks, not to call it back.
local PLAN_WAITS = { ["review pending"] = true, cooldown = true, ["insufficient value"] = true }

local function raid(riders: Force, main: Force)
   -- Before the count, as for the reserve: an ongoing storm finishes cleanly.
   local under = fire.directive(riders)
   if riders.count == 0 then
      force.aim(riders, nil)
      return
   end
   if under then
      head.preempt "riders"
      force.aim(riders, under)
      return
   end
   riders.rally = main.rally
   -- An enemy gun or grenadier at the town's wall is gone out for before
   -- it opens a breach.
   local breacher = walls.breacher
   if breacher then
      head.preempt "riders"
      force.aim(riders, {
         kind = "attack",
         key = "sortie",
         x = breacher.x,
         z = breacher.z,
         why = "sortie at the wall's breachers",
      })
      return
   end
   local threat = sight.threats[1]
   if threat and threat.raid and threat.hits and threat.strength <= riders.strength * 1.5 then
      head.preempt "riders"
      force.aim(riders, {
         kind = "attack",
         key = "threat",
         x = threat.x,
         z = threat.z,
         leash = LEASH,
         why = "raid at home",
      })
      return
   end
   if strategy.stance == "prepare" then
      head.preempt "riders"
      force.aim(
         riders,
         { kind = "hold", key = "rally", x = main.rally.x, z = main.rally.z, why = "peace" }
      )
      return
   end
   local land = world.landmass(world.home)
   local directive, replan, why = head.directive(riders, land)
   if directive then
      launch(riders, directive, 0)
      force.aim(riders, directive)
      return
   end
   local goal = riders.goal
   local prowling = goal ~= nil
      and goal.key == "prowl"
      and world.distance(riders.center, { x = goal.x, z = goal.z }) > 15
   if not replan then
      -- The plan waiting between its looks leaves a prowl under way to go
      -- on: called back each wait, the riders rode out and back again.
      if prowling and PLAN_WAITS[why or ""] then
         return
      end
      force.aim(
         riders,
         { kind = "hold", key = "rally", x = main.rally.x, z = main.rally.z, why = "raid held" }
      )
   else
      -- With nothing to raid known, the riders go looking for some: the
      -- ground nobody has seen, or the enemy's town.
      if prowling then
         return
      end
      local look = intel.unexplored()
      if look == nil then
         for _, start in world.enemy_starts do
            if world.landmass(start) == land then
               look = start
            end
         end
      end
      if look and force.turned_back_by(riders, look) then
         force.aim(riders, {
            kind = "hold",
            key = "rally",
            x = main.rally.x,
            z = main.rally.z,
            why = "soldiers in the way",
         })
         return
      end
      if look then
         force.aim(
            riders,
            { kind = "hold", key = "prowl", x = look.x, z = look.z, why = "looking for prey" }
         )
      else
         force.aim(riders, {
            kind = "hold",
            key = "rally",
            x = main.rally.x,
            z = main.rally.z,
            why = "nothing to raid",
         })
      end
   end
end

-- The scouts ride to the place of an enemy the team has not seen for the
-- longest: its start, then the unexplored ground.
local function scout(scouts: Force)
   if scouts.count == 0 then
      force.aim(scouts, nil)
      return
   end
   local goal = scouts.goal
   if
      goal
      and goal.key ~= "home"
      and world.distance(scouts.center, { x = goal.x, z = goal.z }) > 15
   then
      return
   end
   if goal then
      looked_at[goal.key] = world.seconds
   end
   local land = world.landmass(world.home)
   local head_point, head_key = head.scout_target(land)
   if head_point and head_key then
      force.aim(
         scouts,
         { kind = "hold", key = head_key, x = head_point.x, z = head_point.z, why = "scouting" }
      )
      return
   end
   local best: Point?, key, oldest = nil, "", math.huge
   for index, start in world.enemy_starts do
      local name = "start:" .. index
      local at = looked_at[name] or -math.huge
      if world.landmass(start) == land and at < oldest and world.seconds - at >= SCOUT_SECONDS then
         best, key, oldest = start, name, at
      end
   end
   if best == nil then
      local unexplored = intel.unexplored()
      if unexplored then
         best, key =
            unexplored, "unexplored:" .. math.floor(unexplored.x) .. ":" .. math.floor(unexplored.z)
      end
   end
   if best == nil then
      force.aim(scouts, {
         kind = "hold",
         key = "home",
         x = world.home.x,
         z = world.home.z,
         why = "nothing to look at",
      })
      return
   end
   force.aim(scouts, { kind = "hold", key = key, x = best.x, z = best.z, why = "scouting" })
end

local function restore_scouts(main: Force, riders: Force, scouts: Force)
   local land = world.landmass(world.home)
   local function take(from: Force, available: number)
      for id in from.loose do
         if available <= 0 or scouts.count >= SCOUTS then
            return
         end
         local unit = world.by_id[id]
         if
            not unit
            or unit.squad_id ~= 0
            or lent[id]
            or units.owner(id) ~= TASK
            or world.landmass(unit) ~= land
         then
            continue
         end
         local fact = world.fact(unit)
         if not fact or not fact.mounted then
            continue
         end
         from.loose[id], scouts.loose[id] = nil, true
         from.count -= 1
         scouts.count += 1
         available -= 1
      end
   end
   take(main, SCOUTS)
   take(riders, riders.count - 1)
   if scouts.count == 0 then
      take(riders, 1)
   end
end

-- Behind a closed front the main army meets the enemy in the field before
-- its gates and uses the wall as a fallback, as players do: in their
-- games most deaths of the first minutes of war fall beyond the wall, and
-- in most no enemy dies near it. It stands this far beyond the front's
-- corner. Enemy groups this far beyond the front, on the town's half of
-- the way, are what it weighs; it falls back behind the wall when they
-- outweigh the army in the field past the level's press odds, early
-- enough to pass its gates before the gate keeper shuts them, or once it
-- turns from a fight it lost or could not take in the field; it comes out
-- again once it holds the level's strike odds over them, or none have
-- been seen, for so long.
-- An army this far beyond the front is out in the war, not at the wall.
local FIELD_OUT = 20
local FRONT_WATCH = 120
local SHELTER_HOLD = 30
local SHELTER_REACH = 150
local SHELTER: switch.Timing = { leave_after = SHELTER_HOLD }
local shelter_switch = switch.new()
local sheltered = false
-- Behind the wall, it stands this far inside it.
local INSIDE_WALL = 6

-- Whether the main army fights in front of a closed front: after peace,
-- with a gate to fall back through.
local function walled(): boolean
   return walls.closed and world.seconds >= strategy.peace_end and next(walls.gates) ~= nil
end

-- The point in the field before the front, towards a point or else the
-- nearest enemy: past the front's corner, the front's furthest point from
-- home, so outside it whichever way it lies.
local function field_point(toward: Point?): Point
   local far = walls.radius + FIELD_OUT
   if toward == nil then
      return ahead(far)
   end
   local facing = layout.toward(world.home, toward)
   return world.ground { x = world.home.x + facing.x * far, z = world.home.z + facing.z * far }
end

-- The enemy strength near the front outside it, and the nearest group of it.
local function pressing(): (number, sight.Group?)
   local land = world.landmass(world.home)
   local total, nearest: sight.Group?, least = 0, nil, math.huge
   for _, group in sight.groups do
      if group.landmass ~= land or walls.inside(group) or not intel.home_half(group) then
         continue
      end
      local far = world.distance(group, world.home) - walls.radius
      if far > FRONT_WATCH then
         continue
      end
      total += group.strength * group.confidence
      if far < least then
         nearest, least = group, far
      end
   end
   return total, nearest
end

-- Whether the main army shelters behind the wall now; and the nearest
-- enemy group it weighs.
local function shelter(main: Force): sight.Group?
   local enemy, nearest = pressing()
   if not walled() or world.distance(main.center, world.home) > walls.radius + SHELTER_REACH then
      if sheltered then
         c3.report(
            "wall-shelter",
            { on = false, why = "no wall to hold", own = math.round(main.strength) }
         )
      end
      switch.set(shelter_switch, false)
      sheltered = false
      return nearest
   end
   local odds = main.strength / math.max(1, enemy)
   local beaten = main.state == "retreat" and not walls.inside(main.center)
   -- The odds back must hold up so long: a group seen once more for a
   -- moment does not send the army out and back.
   if
      switch.step(
         shelter_switch,
         enemy > 0 and odds < levels.press or beaten,
         enemy == 0 or odds >= levels.strike,
         SHELTER
      )
   then
      if shelter_switch.on then
         c3.report("wall-shelter", {
            on = true,
            why = if beaten then "fell back from the field" else "outnumbered",
            own = math.round(main.strength),
            enemy = math.round(enemy),
         })
      else
         c3.report("wall-shelter", {
            on = false,
            why = if enemy == 0 then "enemy gone" else "odds back",
            own = math.round(main.strength),
            enemy = math.round(enemy),
         })
      end
   end
   sheltered = shelter_switch.on
   return nearest
end

-- Just inside the gate nearest the army: an army outside the front goes
-- in through it, not into the wall.
local function gate_inside(from: Point): Point?
   local best: Point?, least = nil, math.huge
   for _, gate in walls.gates do
      local far = world.distance(gate, from)
      if far < least then
         best, least = gate, far
      end
   end
   return if best then walls.behind(best, INSIDE_WALL) else nil
end

-- Behind the wall a fight is fought from the wall, not past it: a force
-- that charged an enemy beyond it walked into the wall.
local function behind_goal(at: Point, facing_to: Point, why: string): Goal
   return {
      kind = "hold",
      key = "wall:" .. math.floor(at.x / 8) .. ":" .. math.floor(at.z / 8),
      x = at.x,
      z = at.z,
      facing = layout.toward(at, facing_to),
      leash = walls.radius,
      why = why .. ", behind the wall",
   }
end

-- A sheltering army still outside the front goes in by the gate nearest
-- it whatever it was sent to, fighting nothing on the way: the zero leash
-- keeps it from a fight, and one already begun ends in a fall back to the
-- rally inside the gate.
local function aim_main(main: Force, goal: Goal?)
   if sheltered and goal and not walls.inside(main.center) then
      local gate = gate_inside(main.center)
      if gate then
         goal = {
            kind = "hold",
            key = "wall:gate",
            x = gate.x,
            z = gate.z,
            facing = layout.toward(world.home, gate),
            leash = 0,
            why = "falling back through the gate",
         }
      end
   end
   force.aim(main, goal)
end

-- Behind a closed wall a threat outside it is held at the wall's inner
-- side by the guard, and by the main army when it shelters: the wall and
-- the shooters over it hold it. Otherwise the main army meets it in the
-- field, as far out as the front's corner and a leash more.
local function threat_goal(threat: Threat, why: string, leash: number?, field: boolean?): Goal
   local outside = not walls.inside(threat)
   if field and walled() and not sheltered and outside then
      return {
         kind = "attack",
         key = "threat",
         x = threat.x,
         z = threat.z,
         leash = math.max(leash or 0, walls.radius + FIELD_OUT + LEASH),
         why = why .. ", before the wall",
      }
   end
   local at = if walls.closed and outside then walls.behind(threat, INSIDE_WALL) else nil
   if at then
      return behind_goal(at, threat, why)
   end
   return { kind = "attack", key = "threat", x = threat.x, z = threat.z, leash = leash, why = why }
end

-- An enemy mass coming at the town over land: strong beside the own army,
-- seen lately, and closing on home or already near it. The nearest.
local function approaching_mass(): sight.Group?
   local home = world.home
   local land = world.landmass(home)
   local best: sight.Group?, nearest = nil, math.huge
   for _, group in sight.groups do
      if group.landmass ~= land or group.confidence < MASS_CONFIDENCE then
         continue
      end
      if group.strength * group.confidence < math.max(MASS_LEAST, sight.own * MASS_SHARE) then
         continue
      end
      local far = world.distance(group, home)
      if far > MASS_WATCH then
         continue
      end
      local closing = (home.x - group.x) * group.vx + (home.z - group.z) * group.vz
         > MASS_CLOSING * far
      if (closing or far <= MASS_NEAR) and far < nearest then
         best, nearest = group, far
      end
   end
   return best
end

-- Commit the smallest intact force that can turn the fight in time.
-- If neither can make it, the raiders can pressure that enemy's economy
-- within the usual risk gates, without recalling an army already fighting.
local function help_ally(main: Force): boolean
   local call = relief.call
   if not call then
      helping = 0
      return false
   end
   local reserve = forces.by_job.reserve
   local send_reserve = reserve ~= nil
      and reserve.strength <= sight.own * RELIEF_SHARE
      and relief.can_send(call, reserve)
   if
      not send_reserve
      and ((main.state == "engage" and helping ~= call.ally) or not relief.can_send(call, main))
   then
      helping = 0
      return false
   end
   local goal: Goal = {
      kind = "attack",
      key = "ally:" .. call.ally,
      x = call.point.x,
      z = call.point.z,
      why = "helping an ally",
   }
   local job = if send_reserve then -call.ally else call.ally
   if helping ~= job then
      local eta = if send_reserve then call.reserve_eta else call.eta
      c3.report("ally-help", {
         ally = call.ally,
         enemy = math.round(call.strength),
         need = math.round(call.need),
         reserve = send_reserve,
         eta = math.round(eta :: number),
         window = math.round(call.deadline),
      })
   end
   helping = job
   if send_reserve then
      relief_goal = goal
      return false
   end
   head.preempt "main"
   aim_main(main, goal)
   return true
end

-- Everything at home becomes one body: the guard and the reserve join the
-- main army before contact, never during the fight (balance gives the
-- guard its share back once the mass is gone).
-- Before a closed front the army meets the mass in the field before it,
-- or holds behind the wall when it shelters.
local function concentrate(
   guard: Force,
   main: Force,
   mass: Point,
   strength: number,
   inside: boolean?
)
   -- An enemy at home standing under its guns, its soldiers not coming
   -- on, is met out of their reach: walked at, the army bled to the guns
   -- the whole way and never came to blows.
   if inside and fire.covered(mass) and not force.soldiers_coming(main) then
      inside = false
   end
   local home = world.home
   local toward = layout.toward(home, mass)
   local distance = world.distance(mass, home)
   local ahead = math.min(distance, DEFENCE_AHEAD)
   local point = if inside
      then mass
      else fire.safe(
         world.ground { x = home.x + toward.x * ahead, z = home.z + toward.z * ahead },
         "defence",
         false,
         mass
      )
   local leash = math.max(LEASH * 2, if inside then distance + LEASH else 0)
   local why = "meeting their army"
   if not inside and walled() and not walls.inside(mass) then
      if sheltered then
         local behind = walls.behind(mass, INSIDE_WALL)
         if behind then
            point, why = behind, "holding their army behind the wall"
         end
         toward = layout.toward(point, mass)
      else
         point = field_point(mass)
         leash = math.max(leash, walls.radius + FIELD_OUT + LEASH)
         why = "meeting their army before the wall"
      end
   end
   if forces.defence == nil then
      c3.report(
         "concentrate",
         { x = point.x, z = point.z, enemy = strength, own = sight.own, distance = distance }
      )
   end
   forces.defence = point
   for _, other in { guard, forces.by_job.reserve } do
      if other and other.count > 0 then
         for squad in other.squads do
            main.squads[squad] = true
         end
         for id in other.loose do
            main.loose[id] = true
         end
         table.clear(other.squads)
         table.clear(other.loose)
      end
   end
   force.aim(guard, nil)
   aim_main(main, {
      kind = if inside then "attack" else "hold",
      key = "defence",
      x = point.x,
      z = point.z,
      facing = toward,
      leash = leash,
      why = why,
   })
end

-- The goal that finishes a beaten enemy, if one is beaten.
local function finish(main: Force, land: number, plan: Plan): Goal?
   if main.strength < FINISH_LEAST then
      switch.set(hunting, false)
      finishing = 0
      return nil
   end
   local beaten: intel.Enemy?, least = nil, math.huge
   local kept: intel.Enemy? = nil
   for _, enemy in intel.enemies do
      if not enemy.alive or not enemy.start or world.landmass(enemy.start) ~= land then
         continue
      end
      if world.seconds < (searched[enemy.slot] or -math.huge) then
         continue
      end
      if enemy.slot == finishing then
         kept = enemy
      end
      if
         enemy.estimate
         >= main.strength * (if enemy.slot == finishing then KEEP_SHARE else BEATEN_SHARE)
      then
         continue
      end
      local far = world.distance(enemy.start, main.center)
      if far < least then
         beaten, least = enemy, far
      end
   end
   -- An estimate that rose for a moment does not turn the army back.
   switch.step(hunting, beaten ~= nil, beaten == nil, FINISH)
   if beaten == nil and hunting.on then
      beaten = kept
   end
   if beaten == nil or not beaten.start then
      switch.set(hunting, false)
      finishing = 0
      return nil
   end
   if finishing ~= beaten.slot then
      finishing = beaten.slot
      c3.report("finish", {
         enemy = beaten.slot,
         estimate = math.round(beaten.estimate),
         own = math.round(main.strength),
      })
   end
   local best: Target?, nearest = nil, math.huge
   local current = main.goal
   for _, target in sight.targets do
      if
         target.owner ~= beaten.slot
         or target.landmass ~= land
         or main.strength < target.defence
      then
         continue
      end
      if remembered(main, target, plan) then
         continue
      end
      local far = world.distance(target, main.center)
      -- The target it goes for is kept for one this much nearer.
      if current and current.key == "finish:" .. target.key then
         far /= SWITCH_GAIN
      end
      if far < nearest then
         best, nearest = target, far
      end
   end
   if best then
      return {
         kind = "attack",
         key = "finish:" .. best.key,
         x = best.x,
         z = best.z,
         target = best.id,
         why = "finishing " .. best.kind,
      }
   end
   local start = world.ground(beaten.start, land)
   if world.distance(main.center, start) <= FINISH_ARRIVED then
      searched[beaten.slot] = world.seconds + DROP_SECONDS
      return nil
   end
   local key = "finish:" .. beaten.slot
   local penalty, skip = memory.penalty(start, "assault", plan, key)
   if skip then
      if skip ~= "held off" then
         memory.skip(main.job, "assault", "finish", start, plan, penalty, skip)
      end
      return nil
   end
   return { kind = "attack", key = key, x = start.x, z = start.z, why = "finishing the town" }
end

-- A scout beside a mine must not turn a march around. The guard and
-- local detachments still answer it. A breach or danger to workers
-- bypasses the size threshold, as does a mass approaching the base.
local function needs_army(guard: Force, strength: number, hits: boolean): boolean
   if world.seconds < strategy.peace_end and strength < MASS_LEAST then
      return false
   end
   if strength * GUARD_ODDS <= guard.strength then
      return false
   end
   return hits or strength >= math.min(40, sight.own * 0.1)
end

local function goals(guard: Force, main: Force)
   local pressed = shelter(main)
   local intruder: picture.Group? = picture.groups[1]
   local inside: Point?
   if sheltered then
      for _, group in picture.groups do
         if group.wall_intruder then
            intruder, inside = group, group.wall_intruder
            break
         end
      end
   end
   if
      intruder
      and not inside
      and not needs_army(guard, picture.intruding, picture.threatens_town(intruder))
   then
      intruder = nil
   end
   local attack_intruder = intruder ~= nil and (not sheltered or inside ~= nil)
   local mass = if not intruder then approaching_mass() else nil
   local enemy = inside or intruder or mass or nearest_enemy_start() or sight.threats[1]
   local home = world.home
   local facing = if enemy then layout.toward(world.home, enemy) else { x = 0, z = 1 }
   local distance = if enemy then world.distance(home, enemy) else 0
   local function rally(ahead: number, name: string): Point
      local reach = math.min(ahead, distance)
      return fire.safe(
         world.ground { x = home.x + facing.x * reach, z = home.z + facing.z * reach },
         name,
         nil,
         enemy
      )
   end
   local post = rally(GUARD_AHEAD, "post")
   guard.rally = post
   main.rally = rally(RALLY_AHEAD, "rally")
   -- Before a closed front the army falls back behind the wall: from the
   -- field inside the gate nearest it, and inside, behind the wall facing
   -- the enemy nearest. A rally in the field drew a beaten army back into
   -- the fight it had just lost.
   if walled() and not attack_intruder then
      local gate = if walls.inside(main.center) then nil else gate_inside(main.center)
      main.rally = gate or walls.behind(pressed or field_point(nil), INSIDE_WALL) or main.rally
   end

   if intruder or mass then
      defended_at = world.seconds
   end
   -- A main army losing men to the guns stops walking into their fire,
   -- even to meet an army at the town, unless that army's soldiers come at
   -- it (fire.directive): the guns that shell it there are that army's.
   local under = fire.directive(main, forces.by_job.riders)
   if under then
      head.preempt "main"
      force.aim(main, under)
      return
   end
   if intruder or mass or (forces.defence and world.seconds - defended_at < DEFENCE_HOLD) then
      head.preempt "main"
      if intruder then
         concentrate(guard, main, inside or intruder, intruder.force, attack_intruder)
      elseif mass then
         concentrate(guard, main, mass, mass.strength)
      end
      return
   end
   forces.defence = nil

   -- The guard meets the first threat on own ground; the main army comes
   -- when the guard is not enough.
   local threat = sight.threats[1]
   local main_defends: Threat?
   local breacher = walls.breacher
   if breacher and (forces.by_job.riders == nil or forces.by_job.riders.count == 0) then
      -- Without riders the guard goes out for the wall's breachers.
      force.aim(guard, {
         kind = "attack",
         key = "sortie",
         x = breacher.x,
         z = breacher.z,
         why = "sortie at the wall's breachers",
      })
   elseif threat and world.distance(threat, world.home) <= LEASH then
      force.aim(
         guard,
         threat_goal(threat, if threat.raid then "raid at home" else "enemy at home", LEASH)
      )
      if needs_army(guard, threat.strength, threat.hits) then
         main_defends = threat
      end
   else
      force.aim(guard, {
         kind = "hold",
         key = "post",
         x = post.x,
         z = post.z,
         facing = facing,
         leash = LEASH,
         why = "guarding the town",
      })
   end
   for index = 1, #sight.threats do
      local other = sight.threats[index]
      if
         not main_defends
         and needs_army(guard, other.strength, other.hits)
         and world.distance(other, world.home) <= LEASH * 1.5
      then
         main_defends = other
      end
   end

   if main_defends then
      head.preempt "main"
      -- A threat the guard cannot hold is met by everything at home together.
      aim_main(main, threat_goal(main_defends, "the guard needs help", LEASH * 2, true))
      force.aim(guard, threat_goal(main_defends, "with the main army", LEASH))
      local reserve = forces.by_job.reserve
      if reserve and reserve.count > 0 then
         merge_reserve(main, reserve)
      end
      return
   end
   -- Outnumbered at the front, the army holds behind the wall, facing the
   -- enemy nearest it.
   if sheltered then
      local toward = pressed or field_point(nil)
      local at = walls.behind(toward, INSIDE_WALL)
      if at then
         head.preempt "main"
         aim_main(main, behind_goal(at, toward, "outnumbered at the front"))
         return
      end
   end
   -- What the army brings, for the failure memory's judgement of a target.
   local plan = memory.plan(main)
   if main.state == "retreat" or main.held_back.on then
      head.preempt "main"
      aim_main(main, nil)
      return
   end
   if help_ally(main) then
      return
   end
   local muster = landing.muster(main.count, plan)
   if muster then
      head.preempt "main"
      aim_main(main, {
         kind = "hold",
         key = "embark",
         x = muster.x,
         z = muster.z,
         why = "boarding for a landing",
      })
      -- Each soldier's distance is weighed once, not twice a comparison.
      local far: { [Entity]: number } = {}
      for _, unit in main.units do
         local dx, dz = unit.x - muster.x, unit.z - muster.z
         far[unit] = dx * dx + dz * dz
      end
      local army = table.clone(main.units)
      table.sort(army, function(a: Entity, b: Entity): boolean
         return far[a] < far[b]
      end)
      landing.think(army)
      return
   end
   local land = world.landmass(world.home)
   if strategy.stance ~= "prepare" then
      local directive, replan = head.directive(main, land)
      if directive then
         local goal = siege.direct(main, directive)
         if goal then
            if directive.kind == "attack" then
               launch(main, directive, 0)
            end
            aim_main(main, breach.through(main, goal))
            return
         end
         head.preempt "main"
      end
      -- A breach under way is kept whether the plan waits or looks again:
      -- left on a wait, the army walked back to camp from a half-open wall.
      if not directive then
         local kept = breach.keep(main)
         if kept then
            aim_main(main, kept)
            return
         end
      end
      if replan then
         local finishing_goal = if strategy.stance == "attack"
            then finish(main, land, plan)
            else nil
         if finishing_goal then
            local goal = siege.direct(main, finishing_goal)
            if goal then
               intend(main, goal.key, "finish", goal, plan, goal.target, finishing)
               launch(main, goal, 0)
               aim_main(main, breach.through(main, goal))
               return
            end
         end
      end
   end
   -- Peace forbids harm on their ground, not the walk: the army sets out
   -- so that it stands near their town as peace ends.
   if strategy.stance == "prepare" and enemy and world.landmass(enemy) == land then
      local stage = fire.safe(
         world.ground {
            x = world.home.x + (enemy.x - world.home.x) * PEACE_STAGE,
            z = world.home.z + (enemy.z - world.home.z) * PEACE_STAGE,
         },
         "stage"
      )
      if peace_walk == nil then
         local route =
            c3.query.route(vec.xz(main.center.x, main.center.z), vec.xz(stage.x, stage.z), {})
         peace_walk = if route.reachable then route.length else world.distance(main.center, stage)
      end
      local slowest = math.huge
      for _, unit in main.units do
         local fact = world.fact(unit)
         if fact and fact.speed > 0 then
            slowest = math.min(slowest, fact.speed)
         end
      end
      local walk = (peace_walk :: number)
         / (if slowest < math.huge then slowest * MARCH_PACE else 1)
      if strategy.peace_end - world.seconds <= walk + PEACE_MARGIN then
         if main.goal == nil or main.goal.key ~= "peace-stage" then
            c3.report("peace-march", {
               walk = math.round(walk),
               left = math.round(strategy.peace_end - world.seconds),
               x = math.round(stage.x),
               z = math.round(stage.z),
            })
         end
         -- The reserve walks with it: the strike is the whole field army.
         local reserve = forces.by_job.reserve
         if reserve and reserve.count > 0 then
            merge_reserve(main, reserve)
         end
         aim_main(main, {
            kind = "hold",
            key = "peace-stage",
            x = stage.x,
            z = stage.z,
            facing = layout.toward(stage, enemy),
            why = "ready as peace ends",
         })
         return
      end
   end
   local camp = CAMP[strategy.stance] or 0.2
   local at = world.home
   if enemy then
      -- Out of the reach of a strong enemy group: the camp steps back
      -- towards home until it is clear of every one.
      for _ = 1, 10 do
         local point = {
            x = world.home.x + (enemy.x - world.home.x) * camp,
            z = world.home.z + (enemy.z - world.home.z) * camp,
         }
         local clear = true
         for _, group in sight.groups do
            if
               group.strength * group.confidence >= main.strength * 0.5
               and world.distance(point, group) < CAMP_GAP
            then
               clear = false
               break
            end
         end
         at = point
         if clear or camp <= 0 then
            break
         end
         camp = math.max(0, camp - 0.05)
      end
      at = world.ground(at)
   end
   at = fire.safe(at, "camp")
   -- Before a closed front the camp is in the field before it, not behind it.
   if walled() and world.distance(world.home, at) < walls.radius + FIELD_OUT then
      at = field_point(nil)
   end
   local why = if strategy.stance == "prepare" then "peace" else "no target it can beat"
   aim_main(main, {
      kind = "hold",
      key = "camp:" .. strategy.stance,
      x = at.x,
      z = at.z,
      facing = facing,
      why = why,
   })
end

-- Target weights are forgotten once they expire.
local function prune()
   breach.prune()
   local now = world.seconds
   for key, held in jitter do
      if now - held.at >= JITTER_SECONDS then
         jitter[key] = nil
      end
   end
end

local was_revealed = false

function forces.think()
   prune()
   local guard, main, reserve = ensure "guard", ensure "main", ensure "reserve"
   local riders, scouts, ashore = ensure "riders", ensure "scouts", ensure "landing"
   local transit = ensure "transit"
   -- The dead of the guns' fire are counted against the forces they were
   -- in before this think's members are read.
   memory.losses(forces.by_job)
   fire.observe(forces.list)
   -- One look at the members a think: assigning and balancing go by the
   -- counts and middles of the last think, and what they moved is seen
   -- here.
   local revealed = world.revealed
   if revealed then
      local riding = riders.count
      for id in scouts.loose do
         if riding < strategy.riders then
            riders.loose[id] = true
            riding += 1
         else
            main.loose[id] = true
         end
      end
      for squad in scouts.squads do
         main.squads[squad] = true
      end
      table.clear(scouts.loose)
      table.clear(scouts.squads)
      riders.count, scouts.count = riding, 0
      force.aim(scouts, nil)
   elseif was_revealed then
      restore_scouts(main, riders, scouts)
   end
   was_revealed = revealed
   assign(guard, main, reserve, riders, scouts, ashore, revealed)
   balance(guard, main)
   force.observe_all(forces.list)
   memory.observe(forces.by_job)
   head.think(forces.by_job)
   relief_goal = nil
   local threat = sight.threats[1]
   local danger = threat
      and world.distance(threat, world.home) <= 120
      and needs_army(guard, threat.strength, threat.hits)
   relief.review(
      main,
      reserve,
      strategy.stance ~= "prepare"
         and not forces.defence
         and not danger
         and not needs_army(guard, picture.intruding, true)
   )
   hold_islands(transit)
   goals(guard, main)
   landing.service()
   -- The guns go back to the army once it is no longer at a siege.
   local goal = main.goal
   local sieging = goal ~= nil and string.sub(goal.key, 1, 6) == "siege:"
   if not sieging and siege.target then
      siege.release()
   end
   searaid.think(main.units)
   raiders(main, riders)
   reinforce(main, reserve)
   raid(riders, main)
   if not revealed then
      scout(scouts)
   end
   fight_ashore(ashore)
   strategy.lack(riders.count)
   -- Every force has its goal of this think: the operations it was not sent
   -- on again end.
   memory.track(forces.by_job)
   -- Members the goals merged (the reserve into the main army) join their
   -- force's parts on the next think.
   -- While the main army boards, its formation orders would take the
   -- soldiers off their walk aboard.
   local boarding = landing.boarding()
   for _, f in forces.list do
      local boards = if landing.from then f == transit else f == main
      if not (boarding and boards) and (next(f.squads) ~= nil or next(f.loose) ~= nil) then
         local order = f.goal
         local behind_wall = sheltered
            and (f == main or f == guard)
            and order
            and walls.inside(order)
         force.act(f, if behind_wall then walls.inside else nil)
      end
   end
   if sieging and main.state ~= "retreat" and not main.held_back.on then
      siege.command(main)
   end
   -- The guns bombard only while home is quiet: a defence there needs every
   -- soldier, and the escort was six taken off the line.
   local home_pressed = picture.intruding > 0
      or forces.defence ~= nil
      or force.defending_home(main, main.goal)
      or guard.count > 0 and force.soldiers_coming(guard)
   siege.bombard(
      main,
      if sieging
         then "siege"
         elseif strategy.stance == "prepare" then "peace"
         elseif home_pressed then "defence"
         else nil
   )
end

function forces.draw()
   for _, f in forces.list do
      force.draw(f)
   end
   fire.draw()
   scars.draw()
   head.draw()
end

function forces.save(): Saved
   local saved: Saved =
      { crossing = if landing.here then landing.save() else nil, forces = {}, next_id = next_id }
   for _, f in forces.list do
      local squad_ids, loose_ids = {}, {}
      for squad in f.squads do
         squad_ids[#squad_ids + 1] = squad
      end
      for id in f.loose do
         loose_ids[#loose_ids + 1] = id
      end
      local mission: Mission? = nil
      if f.goal or f.held_back.on or f.state ~= "hold" then
         mission = {
            goal = f.goal,
            rally = f.rally,
            state = f.state,
            since = f.since,
            why = f.why,
            engaged_with = f.engaged_with,
            retreat = if f.held_back.on then f.held_back else nil,
            back_from = f.back_from,
            back_reach = f.back_reach,
            back_odds = f.back_odds,
            staged = f.staged,
         }
      end
      table.insert(
         saved.forces,
         { id = f.id, job = f.job, squads = squad_ids, loose = loose_ids, mission = mission }
      )
   end
   return saved
end

function forces.load(saved: Saved)
   next_id = saved.next_id
   if saved.crossing then
      landing.load(saved.crossing)
   end
   for _, one in saved.forces do
      local job: Job = one.job
      local made = force.new(one.id, job, world.home)
      local mission = one.mission
      if mission then
         made.goal, made.rally, made.state, made.since, made.why =
            mission.goal, mission.rally, mission.state, mission.since, mission.why
         made.engaged_with, made.staged = mission.engaged_with, mission.staged
         if mission.retreat then
            made.held_back = mission.retreat
         end
         made.back_from, made.back_reach, made.back_odds =
            mission.back_from, mission.back_reach, mission.back_odds
      end
      for _, squad in one.squads do
         made.squads[squad] = true
      end
      for _, id in one.loose do
         made.loose[id] = true
         units.claim(TASK, RANK, id)
      end
      forces.list[#forces.list + 1] = made
      -- Garrisons are one an island, not one a job.
      if job ~= "garrison" then
         forces.by_job[job] = made
      end
   end
end

return forces
