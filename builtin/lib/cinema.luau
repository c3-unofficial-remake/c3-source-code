--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The camera rig, screen overlay and pointer of scenarios and client
-- scripts, in Luau over @engine/client. The rig
-- aims the camera at a focus point on the ground from a distance back
-- along the view, at a pitch and a yaw from the map's north. A move holds
-- its thread for its length, so a script reads top to bottom; task.spawn
-- runs one beside another. Time is frame time: it runs while the match
-- is paused.
local client = require "@engine/client"
local task = require "@engine/task"

export type Ease = (t: number) -> number
-- A pose of a path: the focus on the ground (x, z), the distance back
-- from it, the pitch and the yaw in degrees; the path dwells hold seconds on it.
export type Key = {
   x: number,
   z: number,
   distance: number,
   pitch: number,
   yaw: number?,
   hold: number?,
}
-- What the rig looks at or follows: a point on the ground, a unit by its
-- ID, the middle of units by ID or of a set's members, or a function that answers a point
-- (nil once there is nothing left to look at).
export type Target = vector | number | { number } | client.Set | () -> vector?

local cinema = {}

-- Easing curves from 0 to 1, by name where a function takes one.
cinema.ease = table.freeze {
   linear = function(t: number): number
      return t
   end,
   smooth = function(t: number): number
      return t * t * (3 - 2 * t)
   end,
   in_quad = function(t: number): number
      return t * t
   end,
   out_quad = function(t: number): number
      return 1 - (1 - t) * (1 - t)
   end,
   in_out_quad = function(t: number): number
      return if t < 0.5 then 2 * t * t else 1 - (-2 * t + 2) ^ 2 / 2
   end,
   in_cubic = function(t: number): number
      return t * t * t
   end,
   out_cubic = function(t: number): number
      return 1 - (1 - t) ^ 3
   end,
   in_out_cubic = function(t: number): number
      return if t < 0.5 then 4 * t * t * t else 1 - (-2 * t + 2) ^ 3 / 2
   end,
   in_out_sine = function(t: number): number
      return -(math.cos(math.pi * t) - 1) / 2
   end,
}

local function curve(ease: (Ease | string)?): Ease
   if ease == nil then
      return cinema.ease.smooth
   end
   if type(ease) == "function" then
      return ease
   end
   local named = (cinema.ease :: any)[ease]
   if named == nil then
      error(`cinema: no easing curve is named {ease}`, 3)
   end
   return named
end

-- Waits seconds of frame time.
function cinema.wait(seconds: number)
   local finish = client.time.now() + seconds
   while client.time.now() < finish do
      client.time.frame()
   end
end

-- Waits until ready answers true, checking once a frame; raises naming
-- what it waited for once timeout seconds pass. (until is a Luau word.)
function cinema.wait_until(ready: () -> boolean, timeout: number, what: string?)
   local deadline = client.time.now() + timeout
   while not ready() do
      if client.time.now() >= deadline then
         error(`cinema.wait_until: {what or "the condition"} did not hold within {timeout} s`, 2)
      end
      client.time.frame()
   end
end

-- Runs the functions side by side, each in a thread of its own, and
-- waits until every one returned.
function cinema.together(...: () -> ())
   local left = select("#", ...)
   for _, run in { ... } do
      task.spawn(function()
         run()
         left -= 1
      end)
   end
   while left > 0 do
      client.time.frame()
   end
end

-- Runs step(eased progress) once a frame for seconds, from 0 to 1, then
-- once more at 1.
function cinema.tween(seconds: number, ease: (Ease | string)?, step: (t: number) -> ())
   local shape = curve(ease)
   local started = client.time.now()
   if seconds > 0 then
      step(shape(0))
      while true do
         client.time.frame()
         local t = (client.time.now() - started) / seconds
         if t >= 1 then
            break
         end
         step(shape(t))
      end
   end
   step(shape(1))
end

-- The rig: what the camera looks at and from where. lens scales the focal
-- length the start view had at 720 rows, so a shot frames alike at any size.
local rig = {
   started = false,
   focus = vector.zero,
   distance = 60,
   pitch = 45,
   yaw = 0,
   north = 0,
   native = 1,
   lens = 1,
   shaken = vector.zero,
   -- A new command ends a follow running from an older one.
   generation = 0,
}

local function ground(x: number, z: number): vector
   return vector.create(x, client.terrain.surface(vector.create(x, 0, z)), z)
end

local function forward(): vector
   local heading, down = math.rad(rig.north + rig.yaw), math.rad(rig.pitch)
   return vector.create(
      math.sin(heading) * math.cos(down),
      -math.sin(down),
      math.cos(heading) * math.cos(down)
   )
end

local function apply()
   local eye = rig.focus - forward() * rig.distance + rig.shaken
   client.camera.set {
      x = eye.x,
      z = eye.z,
      height = eye.y,
      heading = rig.north + rig.yaw,
      pitch = rig.pitch,
      focal = rig.native * rig.lens * client.camera.get().rows / 720,
   }
end

local function angle(from: number, to: number, t: number): number
   return from + ((to - from + 540) % 360 - 180) * t
end

local function lerp(from: number, to: number, t: number): number
   return from + (to - from) * t
end

-- Takes the camera at the match's start view, which sets the north and
-- the native focal length the yaw and lens count from; the rig's moves
-- start it on their own.
function cinema.start()
   client.camera.reset()
   local seen = client.camera.get()
   rig.north = seen.heading
   rig.native = seen.focal * 720 / seen.rows
   rig.pitch = seen.pitch
   rig.yaw = 0
   rig.lens = 1
   local focus = client.camera.focus()
   rig.focus = ground(focus.x, focus.z)
   rig.distance = vector.magnitude(vector.create(seen.x, seen.height, seen.z) - rig.focus)
   rig.started = true
   rig.generation += 1
   apply()
end

local function begin(): number
   if not rig.started then
      cinema.start()
   end
   rig.generation += 1
   return rig.generation
end

-- Where the target stands on the ground, nil once it is gone.
function cinema.locate(target: Target): vector?
   local at: vector? = nil
   if type(target) == "vector" then
      at = target
   elseif type(target) == "number" then
      local unit = client.unit(target)
      at = if unit then unit.position else nil
   elseif type(target) == "function" then
      at = target()
   elseif type(target) ~= "userdata" then
      -- Units by ID: the middle of those still there.
      local sum, count = vector.zero, 0
      for _, id in target :: { number } do
         local unit = client.unit(id)
         if unit then
            sum += unit.position
            count += 1
         end
      end
      at = if count > 0 then sum / count else nil
   else
      local rows = (target :: client.Set):rows()
      if rows.count > 0 then
         local sum = vector.zero
         for index = 1, rows.count do
            sum += rows:position(index)
         end
         at = sum / rows.count
      end
   end
   return if at then ground(at.x, at.z) else nil
end

-- Jumps to a pose: what it leaves out stays.
function cinema.cut(
   pose: { x: number?, z: number?, distance: number?, pitch: number?, yaw: number? }
)
   begin()
   rig.focus = ground(pose.x or rig.focus.x, pose.z or rig.focus.z)
   rig.distance = pose.distance or rig.distance
   rig.pitch = pose.pitch or rig.pitch
   rig.yaw = pose.yaw or rig.yaw
   apply()
end

-- Eases from where the camera looks to the target over seconds, ending
-- distance back, at the pitch and yaw.
function cinema.fly_to(
   target: Target,
   distance: number,
   pitch: number,
   yaw: number,
   seconds: number,
   ease: (Ease | string)?
)
   begin()
   local to = cinema.locate(target) or rig.focus
   local from, range, down, turned = rig.focus, rig.distance, rig.pitch, rig.yaw
   cinema.tween(seconds, ease, function(t)
      rig.focus = from + (to - from) * t
      rig.distance = lerp(range, distance, t)
      rig.pitch = angle(down, pitch, t)
      rig.yaw = angle(turned, yaw, t)
      apply()
   end)
end

local function catmull(p0: vector, p1: vector, p2: vector, p3: vector, t: number): vector
   return 0.5
      * (
         2 * p1
         + (p2 - p0) * t
         + (2 * p0 - 5 * p1 + 4 * p2 - p3) * (t * t)
         + (3 * p1 - p0 - 3 * p2 + p3) * (t * t * t)
      )
end

-- A Catmull-Rom path through the keys over seconds, holds included.
-- Between holds one ease runs over the length travelled (the eye's and
-- the focus's together), so the camera speeds up and settles once, not at
-- every key.
function cinema.path(seconds: number, keys: { Key }, ease: (Ease | string)?)
   assert(#keys > 0, "cinema.path takes a key at least")
   begin()
   local steps, last = 32, #keys - 1
   local function key(index: number): Key
      return keys[math.clamp(index, 0, last) + 1]
   end
   -- The focus, and distance/pitch/yaw as one vector, at a path parameter.
   local function sample(u: number): (vector, vector)
      local index = math.min(math.floor(u), math.max(last - 1, 0))
      local function focus(offset: number): vector
         local at = key(index + offset)
         return vector.create(at.x, 0, at.z)
      end
      local function shape(offset: number): vector
         local at = key(index + offset)
         return vector.create(at.distance, at.pitch, at.yaw or 0)
      end
      local t = u - index
      return catmull(focus(-1), focus(0), focus(1), focus(2), t),
         catmull(shape(-1), shape(0), shape(1), shape(2), t)
   end
   local function points(u: number): (vector, vector)
      local at, shape = sample(u)
      local heading, down = math.rad(rig.north + shape.z), math.rad(shape.y)
      local look = vector.create(
         math.sin(heading) * math.cos(down),
         -math.sin(down),
         math.cos(heading) * math.cos(down)
      )
      return at - look * shape.x, at
   end
   local arc = { 0 }
   local eye, focus = points(0)
   for index = 1, last * steps do
      local nextEye, nextFocus = points(index / steps)
      arc[index + 1] = arc[index]
         + vector.magnitude(nextEye - eye)
         + vector.magnitude(nextFocus - focus)
      eye, focus = nextEye, nextFocus
   end
   -- The path parameter at a length along it.
   local function at(length: number): number
      if length <= arc[1] then
         return 0
      end
      for index = 2, #arc do
         if arc[index] >= length then
            local span = arc[index] - arc[index - 1]
            return (index - 2 + (if span > 0 then (length - arc[index - 1]) / span else 1)) / steps
         end
      end
      return last
   end
   local function show(u: number)
      local point, shape = sample(u)
      rig.focus = ground(point.x, point.z)
      rig.distance, rig.pitch, rig.yaw = shape.x, shape.y, shape.z
      apply()
   end
   local stops = {}
   local held = 0
   for index = 0, last do
      local hold = keys[index + 1].hold or 0
      held += hold
      if index == 0 or index == last or hold > 0 then
         table.insert(stops, index)
      end
   end
   local moving = math.max(0, seconds - held)
   local total = arc[#arc]
   local finish = client.time.now() + seconds
   show(0)
   cinema.wait(keys[1].hold or 0)
   for stop = 2, #stops do
      local from, to = arc[stops[stop - 1] * steps + 1], arc[stops[stop] * steps + 1]
      local share = if total > 0
         then (to - from) / total
         else (stops[stop] - stops[stop - 1]) / math.max(last, 1)
      cinema.tween(moving * share, ease, function(t)
         show(at(lerp(from, to, t)))
      end)
      cinema.wait(keys[stops[stop] + 1].hold or 0)
   end
   -- A single key has nothing to move: it holds for the whole path.
   cinema.wait(finish - client.time.now())
end

-- Keeps the target in the middle of the view, easing toward it over about
-- smoothing seconds, until another move starts or the target is gone.
-- It runs beside the script, which goes on at once.
function cinema.follow(target: Target, smoothing: number?)
   local mine = begin()
   local lag = math.max(smoothing or 0.4, 0.001)
   task.spawn(function()
      while rig.generation == mine do
         local step = client.time.frame()
         if rig.generation ~= mine then
            return
         end
         local at = cinema.locate(target)
         if not at then
            return
         end
         rig.focus += (at - rig.focus) * (1 - math.exp(-step / lag))
         apply()
      end
   end)
end

-- Follows a target, as cinema.follow does, until it is gone (a shell
-- landed, a unit fallen), raising when it is not gone within timeout.
function cinema.ride(target: Target, smoothing: number?, timeout: number?)
   cinema.follow(target, smoothing)
   cinema.wait_until(function()
      return cinema.locate(target) == nil
   end, timeout or 30, "the target followed is gone")
end

-- Flies to a target at a distance and clicks it, as a player picks a
-- unit to see what it offers, then lingers a moment.
function cinema.pick(target: Target, distance: number)
   cinema.fly_to(target, distance, 37, 30, 1.95)
   cinema.click(target, { seconds = 0.6 })
   cinema.wait(1.55)
end

-- Ends a follow.
function cinema.hold()
   begin()
end

-- Sweeps the yaw by degrees over seconds around where the camera looks,
-- a follow going on meanwhile.
function cinema.orbit(degrees: number, seconds: number, ease: (Ease | string)?)
   if not rig.started then
      cinema.start()
   end
   local from = rig.yaw
   cinema.tween(seconds, ease, function(t)
      rig.yaw = from + degrees * t
      apply()
   end)
end

-- Eases the lens to scale times the native focal length: below 1 wider, above narrower.
function cinema.lens(scale: number, seconds: number, ease: (Ease | string)?)
   if not rig.started then
      cinema.start()
   end
   local from = rig.lens
   cinema.tween(seconds, ease, function(t)
      rig.lens = lerp(from, scale, t)
      apply()
   end)
end

-- Shakes the camera for seconds by up to strength (world units), fading
-- out, on top of what the other moves set meanwhile.
function cinema.shake(seconds: number, strength: number)
   if not rig.started then
      cinema.start()
   end
   cinema.tween(seconds, "linear", function(t)
      local size = strength * (1 - t)
      rig.shaken = vector.create(
         (math.random() * 2 - 1) * size,
         (math.random() * 2 - 1) * size * 0.5,
         (math.random() * 2 - 1) * size
      )
      apply()
   end)
   rig.shaken = vector.zero
   apply()
end

-- Gives the camera back to the player where it stands.
function cinema.release()
   rig.generation += 1
   rig.started = false
   rig.shaken = vector.zero
   client.camera.release()
end

local faded = 0

-- Fades the screen to the opacity (1 covers it, 0 clears it) over seconds,
-- in the colour ("#rrggbb", black when left out).
function cinema.fade(opacity: number, seconds: number, color: string?)
   local from = faded
   cinema.tween(seconds, "linear", function(t)
      faded = lerp(from, opacity, t)
      client.screen.fade(faded, color)
   end)
end

-- Shows a caption, for seconds when given (and then takes it away), else until the next.
function cinema.caption(text: string?, seconds: number?)
   client.screen.caption(text)
   if seconds then
      cinema.wait(seconds)
      client.screen.caption(nil)
   end
end

-- Shows or hides the interface with the markers over the world.
function cinema.interface(shown: boolean)
   client.screen.interface(shown)
   client.screen.markers(shown)
end

-- The pointer, as camera.screen gives screen points.
local pointer = vector.create(0.5, 0, 0.5)
local buttons = { left = false, right = false }

-- Shows or hides the game's cursor at the pointer.
function cinema.cursor(shown: boolean)
   client.screen.cursor(shown)
   client.input.pointer(pointer, buttons.left, buttons.right)
end

-- Where a target or a screen point shows: a vector whose y is -1 is a
-- point of the screen already (as cinema.screen makes one).
-- The pointer stays on the screen, as a mouse does: a target past its
-- edge is aimed at from the edge.
local function spot(target: Target): vector
   local at = if type(target) == "vector" and target.y == -1
      then target
      else cinema.on_screen(target)
   return vector.create(math.clamp(at.x, 0, 1), at.y, math.clamp(at.z, 0, 1))
end

-- A point of the screen, as fractions of the view from its top left.
function cinema.screen(x: number, y: number): vector
   return vector.create(x, -1, y)
end

-- Glides the pointer over seconds to a target or a point of the screen,
-- easing in and out.
function cinema.glide(to: Target, seconds: number)
   local from = pointer
   local at = spot(to)
   local goal = vector.create(at.x, 0, at.z)
   cinema.tween(seconds, nil, function(t)
      pointer = from + (goal - from) * t
      client.input.pointer(pointer, buttons.left, buttons.right)
   end)
end

-- Where the interface element a selector names shows, as
-- a point of the screen; raises while it shows nowhere.
function cinema.ui(selector: string): vector
   local at = client.ui.where(selector) or error(`cinema.ui: the interface shows no {selector}`, 2)
   return cinema.screen(at.x, at.z)
end

-- Waits until the interface shows the element a selector names, at most
-- timeout seconds (10 when left out).
function cinema.wait_shown(selector: string, timeout: number?)
   cinema.wait_until(function()
      return client.ui.shown(selector)
   end, timeout or 10, selector)
end

-- Presses an interface control as the player does (client.ui.press):
-- the pointer glides to it over seconds (0.6 when left out) and rests
-- there a moment first.
function cinema.press_ui(selector: string, seconds: number?)
   cinema.glide(cinema.ui(selector), seconds or 0.6)
   cinema.wait(0.15)
   local why = client.ui.press(selector)
   if why then
      error(why, 2)
   end
end

-- Picks a choice of a select as the player does: the pointer opens its
-- list, glides down to the option over seconds (1 when left out) and
-- presses it.
function cinema.pick_ui(selector: string, choice: string, seconds: number?)
   cinema.press_ui(selector)
   cinema.wait(0.2)
   local option = client.ui.find(choice, nil)
      or error(`cinema.pick_ui: {selector} offers no {choice}`, 2)
   cinema.glide(cinema.ui(option), seconds or 1)
   cinema.wait(0.15)
   local why = client.ui.select(selector, choice)
   if why then
      error(why, 2)
   end
end

-- Asserts an interface call answered nil, raising with its reason.
function cinema.ok(why: string?)
   if why then
      error(why, 2)
   end
end

-- Where a target shows on the screen, raising when it is gone or behind the camera.
function cinema.on_screen(target: Target): vector
   local at = cinema.locate(target) or error("cinema.on_screen: the target is gone", 2)
   return client.camera.screen(at, at.y)
      or error("cinema.on_screen: the target is behind the camera", 2)
end

local function point(at: vector, left: boolean, right: boolean)
   pointer = vector.create(at.x, 0, at.z)
   buttons.left, buttons.right = left, right
   client.input.pointer(pointer, left, right)
end

-- Holds the keys (Input System names: LeftShift, LeftCtrl, LeftAlt,
-- Digit1) on the game's keyboard while run runs, then lets them go.
function cinema.with_keys(keys: { string }, run: () -> ())
   for _, key in keys do
      client.input.hold(key)
   end
   client.time.frame()
   run()
   for _, key in keys do
      client.input.lift(key)
   end
   client.time.frame()
end

-- Presses and lets go of a key, as a hotkey is pressed: the keys given
-- before it held meanwhile (LeftCtrl for Ctrl+1).
function cinema.press(key: string, with: { string }?)
   cinema.with_keys(with or {}, function()
      client.input.hold(key)
      client.time.frame()
      client.time.frame()
      client.input.lift(key)
   end)
end

export type Click = { right: boolean?, double: boolean?, seconds: number?, keys: { string }? }

-- Clicks as a player's mouse does: at the target (or a screen point)
-- after gliding there over seconds (0.6 when left out), with the right
-- button when right, twice when double, the keys held meanwhile.
function cinema.click(target: Target, options: Click?)
   local given: Click = options or {}
   cinema.with_keys(given.keys or {}, function()
      cinema.glide(target, given.seconds or 0.6)
      for _ = 1, if given.double then 2 else 1 do
         point(pointer, not given.right, given.right == true)
         client.time.frame()
         client.time.frame()
         point(pointer, false, false)
         client.time.frame()
      end
   end)
end

export type Drag = { right: boolean?, seconds: number?, keys: { string }? }

-- Drags as a player's mouse does, from one target (or screen point) to
-- another over seconds (1 when left out): with the left button a box
-- selects, with the right an order shows its formation as it is dragged
-- and goes where the drag ends.
function cinema.drag(from: Target, to: Target, options: Drag?)
   local given: Drag = options or {}
   local right = given.right == true
   cinema.glide(from, 0.4)
   cinema.with_keys(given.keys or {}, function()
      point(pointer, not right, right)
      client.time.frame()
      local start, finish = pointer, spot(to)
      cinema.tween(given.seconds or 1, nil, function(t)
         point(start + (finish - start) * t, not right, right)
      end)
      client.time.frame()
      point(pointer, false, false)
      client.time.frame()
   end)
end

-- Clicks, as a player's mouse does, the first command cell the HUD
-- offers enabled whose ID holds the text given (a research, a unit to
-- train): the pointer glides there unhurried and rests on it while its
-- tooltip shows (hover seconds, 1.6 when left out), then clicks. Answers
-- its ID, nil when none is.
function cinema.click_cell(text: string, hover: number?): string?
   for _, cell in client.hud.cells() do
      if cell.enabled and string.find(cell.id, text, 1, true) then
         local found = client.ui.find(cell.id, "commands")
         local spot = found and client.ui.where(found)
         if not spot then
            return nil
         end
         local at = cinema.screen(spot.x, spot.z)
         cinema.glide(at, 1.1)
         cinema.wait(hover or 1.6)
         cinema.click(at, { seconds = 0 })
         return cell.id
      end
   end
   return nil
end

-- Turns the mouse wheel where the pointer stands, a notch at a time over
-- seconds (0.6 when left out): up, above 0, zooms in, over the map or the
-- minimap.
function cinema.wheel(notches: number, seconds: number?)
   local count = math.abs(math.round(notches))
   for _ = 1, count do
      client.input.wheel(if notches > 0 then 1 else -1)
      cinema.wait((seconds or 0.6) / count)
      client.time.frame()
   end
end

return table.freeze(cinema)
