--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- What the catalogs' mapping functions read a section's node with: a field
-- by its path in the node, as text, a number, a flag, an asset key, a
-- record or a list. A reader with a default (or "opt" in its name) accepts
-- a missing field; any other fails the mapping, naming the field.
local S = require "@original/sections"
local Assets = require "@lib/assets"
local M = {}

export type Node = S.Node
export type Reader = S.Reader

local KINDS = { s = "Scalar", o = "Object", a = "Array" }

local function fail(path: string, message: string): never
   error("Cannot map Cossacks section field `" .. path .. "`: " .. message, 0)
end

-- The node at a path of an object, or nil.
local function field(node: Node, path: string): Node?
   if node.k ~= "o" then
      fail(path, "expected an object, got " .. KINDS[node.k])
   end
   return S.find(node, path)
end
M.field = field

local function need(node: Node, path: string): Node
   return field(node, path) or fail(path, "the required field was not found")
end

-- A node that is a scalar, as its text.
function M.text(value: Node, path: string): string
   if value.k == "s" then
      return value.s
   end
   return fail(path, "expected a scalar, got " .. KINDS[value.k])
end
local text = M.text

function M.as_number(value: Node, path: string): number
   local raw = text(value, path)
   -- The original's numbers allow grouping commas before the point.
   local digits = string.gsub(string.match(raw, "^%s*(.-)%s*$") :: string, ",", "")
   local number = string.find(digits, "^[+-]?%d*%.?%d*[eE]?[+-]?%d*$")
      and string.find(digits, "%d")
      and tonumber(digits)
   return number or fail(path, "invalid number `" .. raw .. "`")
end

function M.as_integer(value: Node, path: string): number
   local raw = text(value, path)
   local trimmed = string.match(raw, "^%s*(.-)%s*$") :: string
   return string.find(trimmed, "^[+-]?%d+$") and tonumber(trimmed)
      or fail(path, "invalid integer `" .. raw .. "`")
end

function M.as_flag(value: Node, path: string): boolean
   local raw = text(value, path)
   local lowered = string.lower(string.match(raw, "^%s*(.-)%s*$") :: string)
   if lowered == "true" or raw == "1" then
      return true
   end
   if lowered == "false" or raw == "0" then
      return false
   end
   return fail(path, "invalid boolean `" .. raw .. "`")
end

M.asset = Assets.asset

function M.as_asset(value: Node, path: string): string?
   return M.asset(text(value, path))
end

-- The key of the asset a node names, which may not be blank.
function M.as_file(value: Node, path: string): string
   return M.asset(text(value, path)) or fail(path, "the asset path is blank")
end

-- Scalars ------------------------------------------------------------------
-- The member a field's word names (words.luau); the original's words are
-- case-insensitive.
function M.enum<T>(node: Node, path: string, words: { [string]: T }, default: string?): T
   local word = M.str(node, path, default)
   return words[string.lower(word)] or fail(path, "unknown value `" .. word .. "`")
end

function M.str(node: Node, path: string, default: string?): string
   local value = field(node, path)
   if value == nil and default ~= nil then
      return default
   end
   return text(value or need(node, path), path)
end

function M.opt_str(node: Node, path: string): string?
   local value = field(node, path)
   return value and text(value, path)
end

function M.num(node: Node, path: string, default: number?): number
   local value = field(node, path)
   if value == nil and default ~= nil then
      return default
   end
   return M.as_number(value or need(node, path), path)
end

function M.opt_num(node: Node, path: string): number?
   local value = field(node, path)
   return value and M.as_number(value, path)
end

function M.int(node: Node, path: string, default: number?): number
   local value = field(node, path)
   if value == nil and default ~= nil then
      return default
   end
   return M.as_integer(value or need(node, path), path)
end

function M.flag(node: Node, path: string, default: boolean?): boolean
   local value = field(node, path)
   if value == nil and default ~= nil then
      return default
   end
   return M.as_flag(value or need(node, path), path)
end

-- The key of the asset a field names; nil where the field is missing or blank.
function M.opt_asset(node: Node, path: string): string?
   local value = field(node, path)
   return value and M.as_asset(value, path)
end

function M.need_asset(node: Node, path: string): string?
   return M.as_asset(need(node, path), path)
end

-- Records and lists ----------------------------------------------------------
function M.rec<T>(node: Node, path: string, map: (Node, string) -> T): T
   return map(need(node, path), path)
end

function M.opt_rec<T>(node: Node, path: string, map: (Node, string) -> T): T?
   local value = field(node, path)
   return value and map(value, path)
end

-- A node that is a list, each item mapped. An empty struct has no indices
-- to tell a list from an object; with one, a lone value is a list of one.
function M.items<T>(value: Node, path: string, map: (Node, string) -> T, one: boolean?): { T }
   local items: { Node }
   if value.k == "a" then
      items = value.i
   elseif value.k == "o" and value.n == 0 then
      items = {}
   elseif one then
      items = { value }
   else
      return fail(path, "expected an array, got " .. KINDS[value.k])
   end
   local result = table.create(#items)
   for index, item in ipairs(items) do
      result[index] = map(item, path)
   end
   return result
end

function M.list<T>(node: Node, path: string, map: (Node, string) -> T, one: boolean?): { T }
   return M.items(need(node, path), path, map, one)
end

function M.opt_list<T>(node: Node, path: string, map: (Node, string) -> T, one: boolean?): { T }?
   local value = field(node, path)
   return value and M.items(value, path, map, one)
end

-- The row a mapping builds, or one holding only why it does not map: a
-- file's broken part fails whoever asks for it, not the whole load.
function M.try<T>(map: (...any) -> T, ...: any): T
   local ok, result = pcall(map, ...)
   if ok then
      return result
   end
   return { error = tostring(result) } :: any
end

return M
