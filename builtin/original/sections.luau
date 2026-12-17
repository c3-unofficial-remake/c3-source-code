--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The original's section files (cfg, prop, actor, mat and the rest): the
-- text format, and the references that build one section on another.
-- A value is a node: { k = "s", s = text }, { k = "o", f = fields by
-- lowered name, n = their count } or { k = "a", i = items }.
local Assets = require "@lib/assets"
local M = {}

export type Scalar = { k: "s", s: string }
export type Object = { k: "o", f: { [string]: Node }, n: number }
export type Array = { k: "a", i: { Node } }
export type Node = Scalar | Object | Array
-- A path's step: a lowered field name, an index from 0, or true for an append.
type Step = string | number | true
type Attributes = { [string]: string }
-- An assignment carries a value; a struct its attributes, body and line.
type Statement = {
   path: string,
   value: string?,
   attributes: Attributes?,
   body: { Statement }?,
   line: number?,
}
type Section = { name: string, attributes: Attributes, body: { Statement } }
type Import = { url: string, key: string? }
export type SectionFile = { path: string, imports: { Import }, sections: { Section } }
export type Named = { name: string, root: Node }
export type Reader = {
   first: (string) -> Node,
   named: (string, string) -> Node,
   all: (string) -> { Named },
   whole: (string) -> Node,
   at: (string, string) -> Node,
}

local find, sub, byte, lower = string.find, string.sub, string.byte, string.lower

local function trim(text: string): string
   return string.match(text, "^%s*(.-)%s*$") :: string
end
local function blanks(text: string): string
   return string.match(text, "^[ \t]*(.-)[ \t]*$") :: string
end

function M.scalar(text: string): Scalar
   return { k = "s", s = text }
end
local function object(): Object
   return { k = "o", f = {}, n = 0 }
end
local function array(): Array
   return { k = "a", i = {} }
end

M.normalize = Assets.normalize

-- paths --------------------------------------------------------------------
-- "a.b[0].c[*]" as segments: a lowered field name, an index from 0, or
-- true for an append.
local parsed: { [string]: { Step } } = {}
local function segments(path: string): { Step }
   local known = parsed[path]
   if known then
      return known
   end
   local text = trim(path)
   if text == "" then
      error("Invalid section path `" .. path .. "`: path is empty", 0)
   end
   local result: { Step } = {}
   local function part(raw: string)
      local piece = trim(raw)
      if piece == "" then
         error("Invalid section path `" .. path .. "`: empty path segment", 0)
      end
      local bracket = find(piece, "[", 1, true)
      if not bracket then
         result[#result + 1] = lower(piece)
         return
      end
      if bracket > 1 then
         result[#result + 1] = lower(sub(piece, 1, bracket - 1))
      end
      local rest = sub(piece, bracket)
      while rest ~= "" do
         local close = find(rest, "]", 1, true)
         if byte(rest, 1) ~= 91 or not close then
            error("Invalid section path `" .. path .. "`: unclosed bracket", 0)
         end
         local inner = sub(rest, 2, close - 1)
         if inner == "*" then
            result[#result + 1] = true
         elseif find(inner, "^%d+$") then
            result[#result + 1] = tonumber(inner) :: number
         else
            error("Invalid section path `" .. path .. "`: invalid array index", 0)
         end
         rest = sub(rest, close + 1)
      end
   end
   local start, depth = 1, 0
   for index = 1, #text do
      local character = byte(text, index)
      if character == 91 then
         depth = depth + 1
      elseif character == 93 then
         if depth == 0 then
            error("Invalid section path `" .. path .. "`: unmatched closing bracket", 0)
         end
         depth = depth - 1
      elseif character == 46 and depth == 0 then
         part(sub(text, start, index - 1))
         start = index + 1
      end
   end
   if depth ~= 0 then
      error("Invalid section path `" .. path .. "`: unclosed bracket", 0)
   end
   part(sub(text, start))
   parsed[path] = result
   return result
end

-- values -------------------------------------------------------------------
local function clone(value: Node): Node
   if value.k == "s" then
      local copy: Scalar = { k = "s", s = value.s }
      return copy
   elseif value.k == "o" then
      local fields: { [string]: Node } = {}
      for name, child in pairs(value.f) do
         fields[name] = clone(child)
      end
      local copy: Object = { k = "o", f = fields, n = value.n }
      return copy
   end
   local items: { Node } = table.create(#value.i)
   for index, child in ipairs(value.i) do
      items[index] = clone(child)
   end
   local copy: Array = { k = "a", i = items }
   return copy
end

-- The node at a path, or nil; an append never names one.
local function at(value: Node, path: { Step }): Node?
   for _, segment in ipairs(path) do
      local child: Node?
      if type(segment) == "string" then
         if value.k == "o" then
            child = value.f[segment]
         end
      elseif type(segment) == "number" then
         if value.k == "a" then
            child = value.i[segment + 1]
         end
      end
      if child == nil then
         return nil
      end
      value = child
   end
   return value
end
M.at = at
function M.find(value: Node, path: string): Node?
   return at(value, segments(path))
end

-- Objects merge field by field, arrays item by item; anything else is
-- replaced by what comes in.
local function merge(into: Node, from: Node)
   if into.k == "o" and from.k == "o" then
      for name, child in pairs(from.f) do
         local existing = into.f[name]
         if existing then
            merge(existing, child)
         else
            into.f[name] = child
            into.n = into.n + 1
         end
      end
   elseif into.k == "a" and from.k == "a" then
      for index, child in ipairs(from.i) do
         if into.i[index] then
            merge(into.i[index], child)
         else
            into.i[index] = child
         end
      end
   else
      -- The node becomes the other kind in place: its holders keep it.
      local target, source = into :: any, from :: any
      target.k, target.s, target.f, target.n, target.i =
         source.k, source.s, source.f, source.n, source.i
   end
end

local function container(segment: Step): Node
   if type(segment) == "string" then
      return object()
   end
   return array()
end

-- A container of the other kind may take the next segment only while it
-- holds nothing.
local function ensure(value: Node, segment: Step, where: string)
   local required = type(segment) == "string" and "o" or "a"
   if value.k == required then
      return
   end
   if value.k == "s" or (value.k == "o" and value.n == 0) or (value.k == "a" and #value.i == 0) then
      local target, fresh = value :: any, container(segment) :: any
      target.k, target.s, target.f, target.n, target.i = fresh.k, nil, fresh.f, fresh.n, fresh.i
      return
   end
   error("Invalid section path " .. where .. ": existing parent has wrong container type", 0)
end

-- An object that holds nothing becomes an array in place; the node as it then is.
local function emptyToArray(value: Node): Node
   if value.k == "o" and value.n == 0 then
      local target = value :: any
      target.k, target.f, target.n, target.i = "a", nil, nil, {}
   end
   return value
end

local function insert(value: Node, path: { Step }, index: number, incoming: Node, where: string)
   local segment = path[index]
   local leaf = index == #path
   if type(segment) == "string" then
      if value.k ~= "o" then
         error("Invalid section path " .. where .. ": field requires object parent", 0)
      end
      local child: Node? = value.f[segment]
      if leaf then
         if child then
            merge(child, incoming)
         else
            value.f[segment] = incoming
            value.n = value.n + 1
         end
         return
      end
      local parent: Node
      if child then
         ensure(child, path[index + 1], where)
         parent = child
      else
         parent = container(path[index + 1])
         value.f[segment] = parent
         value.n = value.n + 1
      end
      insert(parent, path, index + 1, incoming, where)
   elseif type(segment) == "number" then
      local list = emptyToArray(value)
      if list.k ~= "a" then
         error("Invalid section path " .. where .. ": index requires array parent", 0)
      end
      local items = list.i
      local count = #items
      if segment > count then
         error("Invalid section path " .. where .. ": sparse array index", 0)
      end
      if leaf then
         if segment == count then
            items[count + 1] = incoming
         else
            merge(items[segment + 1], incoming)
         end
         return
      end
      if segment == count then
         items[count + 1] = container(path[index + 1])
      end
      local child = items[segment + 1]
      ensure(child, path[index + 1], where)
      insert(child, path, index + 1, incoming, where)
   else
      local list = emptyToArray(value)
      if list.k ~= "a" then
         error("Invalid section path " .. where .. ": append requires array parent", 0)
      end
      local items = list.i
      if leaf then
         items[#items + 1] = incoming
         return
      end
      local child = container(path[index + 1])
      items[#items + 1] = child
      insert(child, path, index + 1, incoming, where)
   end
end

-- text ---------------------------------------------------------------------
local function attributes(content: string?, where: string): Attributes
   local result: Attributes = {}
   if not content then
      return result
   end
   for raw in string.gmatch(content, "[^;]+") do
      local pair = trim(raw)
      if pair ~= "" then
         local separator = find(pair, "=", 1, true)
         if not separator then
            error(where .. ": invalid attribute `" .. pair .. "`", 0)
         end
         local name = trim(sub(pair, 1, separator - 1))
         if result[name] ~= nil then
            error(where .. ": duplicate attribute `" .. name .. "`", 0)
         end
         result[name] = trim(sub(pair, separator + 1))
      end
   end
   return result
end

-- "{ ... }" with nothing after it: its inside, else nil.
local function block(text: string): string?
   if #text < 2 or byte(text, 1) ~= 123 then
      return nil
   end
   local close = find(text, "}", 1, true)
   if not close or blanks(sub(text, close + 1)) ~= "" then
      return nil
   end
   return sub(text, 2, close - 1)
end

-- Whether text opens with the keyword, and the attributes behind it.
local function begins(text: string, keyword: string): (boolean, string?)
   if sub(text, 1, #keyword) ~= keyword then
      return false
   end
   local rest = blanks(sub(text, #keyword + 1))
   if rest == "" then
      return true, nil
   end
   local inside = block(rest)
   return inside ~= nil, inside
end

-- A file as { path, imports = { { url, key } }, sections = { { name,
-- attributes, body } } }; a body node is { path, value } or { path,
-- attributes, body }.
function M.parse(path: string, text: string): SectionFile
   if sub(text, 1, 3) == "\239\187\191" then
      text = sub(text, 4)
   end
   local imports: { Import }, sections: { Section } = {}, {}
   local section: Section?
   local structs: { Statement } = {}
   local number, position, length = 0, 1, #text
   while position <= length do
      local stop = find(text, "[\r\n]", position)
      local raw
      if not stop then
         raw = sub(text, position)
         position = length + 1
      else
         raw = sub(text, position, stop - 1)
         position = stop + 1
         if byte(text, stop) == 13 and byte(text, position) == 10 then
            position = position + 1
         end
      end
      number = number + 1
      local comment = find(raw, "//", 1, true)
      local line = comment and sub(raw, 1, comment - 1) or raw
      if find(line, "[^%s%-]") then
         local where = "Invalid Cossacks 3 section file " .. path .. ":" .. number
         local code = blanks(line)
         local function push(node: Statement)
            local open: Statement? = structs[#structs]
            local body = if open then open.body :: { Statement } else (section :: Section).body
            body[#body + 1] = node
         end
         local header = block(code)
         if code == "section.end" then
            if #structs ~= 0 then
               error(where .. ": section.end before struct.end", 0)
            end
            if not section then
               error(where .. ": section.end without section.begin", 0)
            end
            -- The original's editor may write an object's properties as
            -- unnamed sections; each is found by its class, as named ones are.
            if section.name == "" then
               for _, node in ipairs(section.body) do
                  local value = node.value
                  if value and lower(node.path) == "classname" then
                     section.name = lower(value)
                     break
                  end
               end
            end
            sections[#sections + 1] = section
            section = nil
         elseif code == "struct.end" then
            local frame = table.remove(structs)
            if not frame then
               error(where .. ": struct.end without struct.begin", 0)
            end
            push(frame)
         elseif header then
            if section or #structs ~= 0 or #sections ~= 0 then
               error(where .. ": header attributes are only valid before sections", 0)
            end
            local named = attributes(header, where)
            if not named.refurl or named.refurl == "" then
               error(where .. ": import requires refurl", 0)
            end
            imports[#imports + 1] = { url = named.refurl, key = named.refkey }
         else
            local equals, colon = find(code, "=", 1, true), find(code, ":", 1, true)
            local done = false
            if colon and (not equals or colon < equals) then
               local left, right = trim(sub(code, 1, colon - 1)), blanks(sub(code, colon + 1))
               local opens, inside = begins(right, "section.begin")
               if left ~= "" and opens then
                  if section then
                     error(where .. ": section.begin inside section", 0)
                  end
                  section = { name = left, attributes = attributes(inside, where), body = {} }
               else
                  opens, inside = begins(right, "struct.begin")
                  if left == "" or not opens then
                     error(where .. ": invalid section syntax", 0)
                  end
                  if not section then
                     error(where .. ": struct outside section", 0)
                  end
                  structs[#structs + 1] = {
                     path = left,
                     attributes = attributes(inside, where),
                     body = {},
                     line = number,
                  }
               end
               done = true
            end
            if not done then
               local opens, inside = begins(code, "section.begin")
               if opens then
                  if section then
                     error(where .. ": section.begin inside section", 0)
                  end
                  section = { name = "", attributes = attributes(inside, where), body = {} }
               else
                  local target = equals and trim(sub(code, 1, equals - 1)) or ""
                  if target == "" then
                     error(where .. ": invalid section syntax", 0)
                  end
                  if not section then
                     error(where .. ": assignment outside section", 0)
                  end
                  push { path = target, value = trim(sub(code, (equals :: number) + 1)) }
               end
            end
         end
      end
   end
   if #structs ~= 0 then
      error("Invalid Cossacks 3 section file " .. path .. ": unclosed struct", 0)
   end
   if section then
      error("Invalid Cossacks 3 section file " .. path .. ": unclosed section", 0)
   end
   return { path = path, imports = imports, sections = sections }
end

-- references ---------------------------------------------------------------
-- "a.b.c[1]" names itself, then "b.c[1]", "c[1]" and at last "[1]".
local function candidates(key: string): { string }
   local candidate = (string.gsub(trim(key), "^%.+", ""))
   local result: { string } = {}
   while candidate ~= "" do
      result[#result + 1] = candidate
      local separator = find(candidate, ".", 1, true)
      if not separator then
         break
      end
      candidate = sub(candidate, separator + 1)
   end
   local last = result[#result]
   local bracket = last and find(last, "[", 1, true)
   if bracket then
      local suffix = sub(last, bracket)
      if not table.find(result, suffix) then
         result[#result + 1] = suffix
      end
   end
   return result
end

-- A reader over files: load(path) answers a parsed file. It resolves
-- each section once and hands out copies, as every use builds on its own.
function M.reader(load: (string) -> SectionFile): Reader
   local resolved: { [string]: Node } = {}
   local resolveSection: (SectionFile, number, { string }) -> Node
   local resolveNamed: (SectionFile, string, { string }) -> Node?

   local function file(path: string): SectionFile
      return load(M.normalize(path))
   end

   local function id(doc: SectionFile, index: number): string
      local name = doc.sections[index].name
      return doc.path .. ":" .. (name == "" and "#" .. (index - 1) or name)
   end
   local function enter(stack: { string }, entry: string)
      if table.find(stack, entry) then
         error(
            "Recursive Cossacks 3 section reference: "
               .. table.concat(stack, " -> ")
               .. " -> "
               .. entry,
            0
         )
      end
      stack[#stack + 1] = entry
   end

   local function valueIn(doc: SectionFile, key: string, stack: { string }): Node?
      local names = candidates(key)
      for index = 1, #doc.sections do
         if not table.find(stack, id(doc, index)) then
            local root = resolveSection(doc, index, stack)
            for _, candidate in ipairs(names) do
               local value = M.find(root, candidate)
               if value then
                  return clone(value)
               end
            end
         end
      end
      return nil
   end
   local function lookup(doc: SectionFile, key: string, stack: { string }): Node?
      local named = resolveNamed(doc, key, stack)
      return named and clone(named) or valueIn(doc, key, stack)
   end

   resolveNamed = function(doc: SectionFile, name: string, stack: { string }): Node?
      for index, section in ipairs(doc.sections) do
         if section.name == name then
            return resolveSection(doc, index, stack)
         end
      end
      for _, import in ipairs(doc.imports) do
         local found = resolveNamed(
            file(import.url),
            (import.key and import.key ~= "") and import.key or name,
            stack
         )
         if found then
            return found
         end
      end
      return nil
   end

   -- What a referring struct starts from: another file's section or value,
   -- a value of an enclosing struct, a section of this file, a value of
   -- one, or what an import names.
   local function structBase(
      doc: SectionFile,
      tree: Node,
      scopes: { Node },
      structure: Statement,
      stack: { string }
   ): Node?
      local named: Attributes = structure.attributes or {}
      local reference: string? = named.refkey
      local keyed = reference ~= nil and reference ~= ""
      local key: string = if reference and keyed then reference else structure.path
      local url: string? = named.refurl
      if url and url ~= "" then
         local target = file(url)
         if not keyed then
            if #target.sections == 0 then
               error("Section file has no sections: " .. target.path, 0)
            end
            return clone(resolveSection(target, 1, stack))
         end
         return lookup(target, key, stack)
      end
      for _, candidate in ipairs(candidates(key)) do
         for index = #scopes, 1, -1 do
            local value = M.find(scopes[index], candidate)
            if value then
               return clone(value)
            end
         end
         local value = M.find(tree, candidate)
         if value then
            return clone(value)
         end
      end
      local section = resolveNamed(doc, key, stack)
      if section then
         return clone(section)
      end
      local value = valueIn(doc, key, stack)
      if value then
         return value
      end
      for _, import in ipairs(doc.imports) do
         value =
            lookup(file(import.url), (import.key and import.key ~= "") and import.key or key, stack)
         if value then
            return value
         end
      end
      return nil
   end

   local function overlay(
      doc: SectionFile,
      tree: Node,
      body: { Statement },
      scopes: { Node },
      stack: { string }
   )
      for _, node in ipairs(body) do
         local where = doc.path .. " `" .. node.path .. "`"
         local text = node.value
         if text then
            insert(tree, segments(node.path), 1, M.scalar(text), where)
         else
            local named, inner, line =
               node.attributes :: Attributes, node.body :: { Statement }, node.line :: number
            local first: Statement? = inner[1]
            local value: Node
            if named.refurl ~= nil or named.refkey ~= nil then
               local base = structBase(doc, tree, scopes, node, stack)
               if not base then
                  error(
                     "Section reference `"
                        .. (named.refkey or node.path)
                        .. "` was not resolved in "
                        .. doc.path
                        .. ":"
                        .. line,
                     0
                  )
               end
               if base.k == "s" then
                  error("Struct reference resolves to a scalar in " .. doc.path .. ":" .. line, 0)
               end
               value = base
            elseif first and type(segments(first.path)[1]) ~= "string" then
               value = array()
            else
               value = object()
            end
            scopes[#scopes + 1] = tree
            overlay(doc, value, inner, scopes, stack)
            scopes[#scopes] = nil
            insert(tree, segments(node.path), 1, value, where)
         end
      end
   end

   resolveSection = function(doc: SectionFile, index: number, stack: { string }): Node
      local entry = id(doc, index)
      if table.find(stack, entry) then
         error(
            "Recursive Cossacks 3 section reference: "
               .. table.concat(stack, " -> ")
               .. " -> "
               .. entry,
            0
         )
      end
      local cache = doc.path .. ":#" .. index
      if resolved[cache] then
         return clone(resolved[cache])
      end
      enter(stack, entry)
      local section = doc.sections[index]
      local url: string?, key: string? = section.attributes.refurl, section.attributes.refkey
      local tree: Node
      if url and url ~= "" then
         local target = file(url)
         if key and key ~= "" then
            local named = resolveNamed(target, key, stack)
            if not named then
               error("Section `" .. key .. "` was not found in " .. target.path, 0)
            end
            tree = clone(named)
         else
            if #target.sections == 0 then
               error("Section file has no sections: " .. target.path, 0)
            end
            tree = clone(resolveSection(target, 1, stack))
         end
      elseif key and key ~= "" then
         local named = resolveNamed(doc, key, stack)
         if not named then
            error("Section `" .. key .. "` was not found in " .. doc.path, 0)
         end
         tree = clone(named)
      else
         tree = object()
      end
      overlay(doc, tree, section.body, {}, stack)
      resolved[cache] = tree
      stack[#stack] = nil
      return tree
   end

   local function all(doc: SectionFile, stack: { string }, into: { Named }): { Named }
      enter(stack, doc.path .. ":*")
      for _, import in ipairs(doc.imports) do
         local target = file(import.url)
         if import.key and import.key ~= "" then
            local root = resolveNamed(target, import.key, stack)
            if root then
               into[#into + 1] = { name = import.key, root = root }
            end
         else
            all(target, stack, into)
         end
      end
      for index, section in ipairs(doc.sections) do
         into[#into + 1] = { name = section.name, root = resolveSection(doc, index, stack) }
      end
      stack[#stack] = nil
      return into
   end

   -- The file's first section.
   local function first(path: string): Node
      local doc = file(path)
      if #doc.sections == 0 then
         error("Section file has no sections: " .. doc.path, 0)
      end
      return resolveSection(doc, 1, {})
   end

   -- The section of that name, in the file or in what it imports.
   local function named(path: string, name: string): Node
      local doc = file(path)
      return resolveNamed(doc, name, {})
         or error("Section `" .. name .. "` was not found in " .. doc.path, 0)
   end

   -- The file as one value: its first section where that has no name,
   -- else its sections by name, its own over those it imports.
   local function whole(path: string): Node
      local doc = file(path)
      if #doc.sections ~= 0 and doc.sections[1].name == "" then
         return resolveSection(doc, 1, {})
      end
      local root = object()
      for _, section in ipairs(all(doc, {}, {})) do
         local name = lower(section.name)
         if not root.f[name] then
            -- As a section is found by its name: the file's own first.
            root.f[name] = resolveNamed(doc, section.name, {}) or section.root
            root.n += 1
         end
      end
      return root
   end

   -- What a reference to a file's key starts from: a section of that
   -- name, or a value in one.
   local function at(path: string, key: string): Node
      local doc = file(path)
      return lookup(doc, key, {})
         or error("Section `" .. key .. "` was not found in " .. doc.path, 0)
   end

   -- Every section, imported ones first, as { name, root }.
   return {
      first = first,
      named = named,
      all = function(path: string): { Named }
         return all(file(path), {}, {})
      end,
      whole = whole,
      at = at,
   }
end

-- A section value from Luau: a text, a number or a flag is a scalar, a
-- list an array of such values, any other table an object over the base's
-- fields, named in any case. A node is taken as it is.
local function node(value: any, base: Node?): Node
   local kind = type(value)
   if kind == "string" then
      return M.scalar(value)
   end
   if kind == "boolean" then
      return M.scalar(value and "True" or "False")
   end
   if kind == "number" then
      return M.scalar(tostring(value))
   end
   if kind ~= "table" then
      error("a section holds texts, numbers, flags, lists and blocks, not a " .. kind, 0)
   end
   if
      (value.k == "s" and type(value.s) == "string")
      or (value.k == "o" and type(value.f) == "table")
      or (value.k == "a" and type(value.i) == "table")
   then
      return value
   end
   local over: Object? = if base and base.k == "o" then base else nil
   if value[1] ~= nil or (next(value) == nil and not over) then
      local items: { Node } = table.create(#value)
      for index, item in ipairs(value) do
         items[index] = node(item, nil)
      end
      return { k = "a", i = items }
   end
   local fields: { [string]: Node }, count = {}, 0
   if over then
      fields, count = table.clone(over.f), over.n
   end
   for key, item in pairs(value) do
      if type(key) ~= "string" then
         error("a block's fields are named, and a list has no holes", 0)
      end
      local name = lower(key)
      if not fields[name] then
         count += 1
      end
      fields[name] = node(item, fields[name])
   end
   return { k = "o", f = fields, n = count }
end

-- A new section value: the base with the overrides over it, block by
-- block; a list, a text, a number or a flag replaces what the base holds.
-- The base is not changed, and what the overrides leave alone is shared
-- with it: a section value is never changed once it is built.
function M.extend(base: Node, overrides: any): Node
   return node(overrides, base)
end

return M
