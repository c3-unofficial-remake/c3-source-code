--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- What the original's custom object file says of an object's points: where
-- builders stand, where units come out, where carriers deliver, where
-- shots leave, the ground mark and a ship's hull box. The original's
-- points face its own way: here they are in the game's axes, its Z turned.
local S = require "@original/sections"
local R = require "@original/rows"
type Node = R.Node

export type Custom = {
   builder_points: { C3GroundPoint }?,
   exits: { C3Point }?,
   delivery_point: C3GroundPoint?,
   decal: C3SiteDecal?,
   shot_points: { C3ShotPoint }?,
   hull: C3Box?,
}

local function builder_point(n: Node): C3GroundPoint
   return { x = R.num(n, "x"), z = -R.num(n, "y") }
end

local function exit(n: Node): C3Point
   return { x = R.num(n, "X"), y = R.num(n, "Y"), z = -R.num(n, "Z") }
end

-- An arc and a mount count only where the point is flagged to have them.
local function shot_point(n: Node): C3ShotPoint
   local turns, mounted = R.flag(n, "bcustomdir", false), R.flag(n, "bcustomweaponind", false)
   return {
      x = R.num(n, "X"),
      y = R.num(n, "Y"),
      z = -R.num(n, "Z"),
      minimum_angle = if turns then R.num(n, "minangle") else nil,
      maximum_angle = if turns then R.num(n, "maxangle") else nil,
      slot = if mounted then R.int(n, "weaponind") else nil,
   }
end

-- A box left unused, or empty, as the fishing boat's is on purpose, is no hull.
local function hull(n: Node): C3Box?
   local box: C3Box = {
      minimum_x = R.num(n, "minx"),
      minimum_y = R.num(n, "miny"),
      minimum_z = R.num(n, "minz"),
      maximum_x = R.num(n, "maxx"),
      maximum_y = R.num(n, "maxy"),
      maximum_z = R.num(n, "maxz"),
   }
   local filled = (box.minimum_x :: number) < (box.maximum_x :: number)
      and (box.minimum_y :: number) < (box.maximum_y :: number)
      and (box.minimum_z :: number) < (box.maximum_z :: number)
   return if R.flag(n, "buse") and filled then box else nil
end

local function custom(n: Node): Custom
   return {
      builder_points = R.opt_list(n, "BuilderPoints", builder_point),
      exits = R.opt_list(n, "ExitPoints", exit),
      delivery_point = R.opt_rec(n, "ResourcePoint", function(point: Node): C3GroundPoint
         return { x = R.num(point, "X"), z = -R.num(point, "Z") }
      end),
      shot_points = R.opt_list(n, "ShotPoints", shot_point),
      decal = R.opt_rec(n, "Decal", function(decal: Node): C3SiteDecal
         return {
            scale = R.num(decal, "scale"),
            offset_x = R.num(decal, "offx"),
            offset_y = R.num(decal, "offy"),
            angle = R.num(decal, "angle"),
         }
      end),
      hull = R.opt_rec(n, "CustomAABB", hull),
   }
end

-- Every object's custom points by its lowered name; read gives a file of
-- the game's data its text.
return function(read: (string) -> string?): { [string]: Custom }
   local path = "data/game/var/objcustom.cfg"
   local file = S.parse(path, read(path) or error("the game has no " .. path, 0))
   local reader = S.reader(function(): S.SectionFile
      return file
   end)
   local byName: { [string]: Custom } = {}
   for _, section in ipairs(reader.all(path)) do
      for _, entry in
         ipairs(R.items(section.root, "$", function(n: Node)
            return { name = R.str(n, "sid"), custom = custom(n) }
         end))
      do
         local name = string.lower(entry.name)
         if byName[name] then
            error("the custom object file names '" .. entry.name .. "' twice", 0)
         end
         byName[name] = entry.custom
      end
   end
   return byName
end
