--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The original's data files as its map generator reads them: sections and
-- structs as nodes that keep every assignment and every child in file
-- order, with no reference resolved. This is the generator scripts' own
-- reading, which differs from the engine's (assets/sections).
local M = {}

export type Cfg = {
   name: string?,
   -- Every value a key was given, in order, and the keys in first-seen order.
   values: { [string]: { string } },
   keys: { string },
   -- Every child under a key ("[*]" for an unnamed one), and those keys in order.
   children: { [string]: { Cfg } },
   groups: { string },
}

local function trim(text: string): string
   return (string.match(text, "^%s*(.-)%s*$")) :: string
end

-- The last value a key was given, or nil.
function M.value(node: Cfg, key: string): string?
   local values = node.values[key]
   return values and values[#values]
end

-- The last child under a key, or nil.
function M.child(node: Cfg, key: string): Cfg?
   local children = node.children[key]
   return children and children[#children]
end

-- Every child under a key; the unnamed ones by default.
function M.list(node: Cfg, key: string?): { Cfg }
   return node.children[key or "[*]"] or {}
end

function M.parse(text: string): { Cfg }
   -- The separators Python's splitlines knows, as the reference reader split.
   text = string.gsub(
      string.gsub(string.gsub(text, "\194\133", "\n"), "\226\128\168", "\n"),
      "\226\128\169",
      "\n"
   )
   local roots: { Cfg }, stack: { Cfg } = {}, {}
   for raw in
      string.gmatch(
         string.gsub(text, "\r\n", "\n") .. "\n",
         "([^\r\n\v\f\28\29\30]*)[\r\n\v\f\28\29\30]"
      )
   do
      local line = trim(raw)
      if
         line == ""
         or string.sub(line, 1, 2) == "//"
         or (string.sub(line, 1, 1) == "{" and string.sub(line, -1) == "}")
      then
         continue
      end
      -- "name : struct.begin {attributes}", the name and the attributes optional.
      local head = line
      local bare = string.match(line, "^(.-)%s+{.*}$")
      if bare and string.find(bare, "%.begin$") then
         head = bare
      end
      local name, kind = string.match(head, "^(.-)%s*:%s*(%a+)%.begin$")
      local begins = (name ~= nil and name ~= "" and (kind == "section" or kind == "struct"))
         or head == "section.begin"
         or head == "struct.begin"
      if begins then
         if head == "section.begin" or head == "struct.begin" then
            name = nil
         end
         local node: Cfg = { name = name, values = {}, keys = {}, children = {}, groups = {} }
         local parent = stack[#stack]
         if parent then
            local key = name or "[*]"
            if not parent.children[key] then
               parent.children[key] = {}
               parent.groups[#parent.groups + 1] = key
            end
            table.insert(parent.children[key], node)
         else
            roots[#roots + 1] = node
         end
         stack[#stack + 1] = node
      elseif line == "section.end" or line == "struct.end" then
         if #stack == 0 then
            error("unmatched " .. line, 0)
         end
         stack[#stack] = nil
      else
         local equals = string.find(line, "=", 1, true)
         if equals then
            local node = stack[#stack]
            if not node then
               error("assignment outside section: " .. line, 0)
            end
            local key = trim(string.sub(line, 1, equals - 1))
            if not node.values[key] then
               node.values[key] = {}
               node.keys[#node.keys + 1] = key
            end
            table.insert(node.values[key], trim(string.sub(line, equals + 1)))
         end
      end
   end
   if #stack > 0 then
      error("unterminated cfg section", 0)
   end
   return roots
end

return M
