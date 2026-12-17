--!nonstrict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Lexer and parser of the original's script language. Produces a
-- plain-table AST.
-- Identifiers are case-insensitive: every name carries `l` (lowercase key).
local M = {}

local KEYWORDS = {}
for w in
   ([[and array begin case class const constructor destructor div do downto else end
  exit for function global if mod nil not of or private procedure protected public
  repeat shl shr then to type until var while xor break continue forward out]]):gmatch "%S+"
do
   KEYWORDS[w] = true
end

local function lex(src, fname)
   local toks, n = {}, 0
   local i, len, line = 1, #src, 1
   local sub, byte, find = string.sub, string.byte, string.find
   local function push(t, v, extra)
      n = n + 1
      local tk = { t = t, v = v, line = line }
      if extra then
         for k, x in pairs(extra) do
            tk[k] = x
         end
      end
      toks[n] = tk
   end
   while i <= len do
      local c = byte(src, i)
      if c == 10 then
         line = line + 1
         i = i + 1
      elseif c == 32 or c == 9 or c == 13 then
         i = i + 1
      elseif c == 47 and byte(src, i + 1) == 47 then -- //
         local e = find(src, "\n", i, true) or len + 1
         i = e
      elseif c == 123 then -- { comment }
         local e = find(src, "}", i + 1, true) or len
         for _ in sub(src, i, e):gmatch "\n" do
            line = line + 1
         end
         i = e + 1
      elseif c == 40 and byte(src, i + 1) == 42 then -- (* *)
         local _, e = find(src, "*)", i + 2, true)
         e = e or len
         for _ in sub(src, i, e):gmatch "\n" do
            line = line + 1
         end
         i = e + 1
      elseif (c >= 65 and c <= 90) or (c >= 97 and c <= 122) or c == 95 then
         local s, e = find(src, "^[%w_]+", i)
         local w = sub(src, s, e)
         local l = w:lower()
         if KEYWORDS[l] then
            push("kw", l)
         else
            push("id", w, { l = l })
         end
         i = e + 1
      elseif c >= 48 and c <= 57 then
         local s, e = find(src, "^%d+", i)
         local isfloat = false
         if
            byte(src, e + 1) == 46
            and byte(src, e + 2) ~= 46
            and (byte(src, e + 2) or 0) >= 48
            and (byte(src, e + 2) or 0) <= 57
         then
            local _, e2 = find(src, "^%.%d+", e + 1)
            e = e2
            isfloat = true
         end
         local _, e3 = find(src, "^[eE][%+%-]?%d+", e + 1)
         if e3 then
            e = e3
            isfloat = true
         end
         local txt = sub(src, s, e)
         if isfloat then
            push("num", tonumber(txt), { float = true })
         else
            push("num", tonumber(txt))
         end
         i = e + 1
      elseif c == 36 then -- $hex
         local s, e = find(src, "^%x+", i + 1)
         push("num", tonumber(sub(src, s, e), 16))
         i = e + 1
      elseif c == 39 or c == 35 then -- string literal with #nn
         local parts = {}
         while i <= len do
            local ch = byte(src, i)
            if ch == 39 then
               local j = i + 1
               local buf = {}
               while true do
                  local q = find(src, "'", j, true)
                  if not q then
                     error(fname .. ":" .. line .. ": unterminated string")
                  end
                  buf[#buf + 1] = sub(src, j, q - 1)
                  if byte(src, q + 1) == 39 then
                     buf[#buf + 1] = "'"
                     j = q + 2
                  else
                     j = q + 1
                     break
                  end
               end
               parts[#parts + 1] = table.concat(buf)
               i = j
            elseif ch == 35 then
               local s, e = find(src, "^#%$?%x+", i)
               local num = sub(src, s + 1, e)
               if num:sub(1, 1) == "$" then
                  num = tonumber(num:sub(2), 16)
               else
                  num = tonumber(num)
               end
               parts[#parts + 1] = string.char(num % 256)
               i = e + 1
            else
               break
            end
         end
         push("str", table.concat(parts))
      else
         local two = sub(src, i, i + 1)
         if
            two == ":="
            or two == "<="
            or two == ">="
            or two == "<>"
            or two == ".."
            or two == "+="
            or two == "-="
         then
            push("op", two)
            i = i + 2
         else
            push("op", sub(src, i, i))
            i = i + 1
         end
      end
   end
   push("eof", "<eof>")
   return toks
end
M.lex = lex

-- Parser ---------------------------------------------------------------
local P = {}
P.__index = P

local function perr(p, msg)
   local tk = p.toks[p.pos]
   error({
      parse = true,
      msg = string.format("%s:%d: %s (at %s '%s')", p.fname, tk.line, msg, tk.t, tostring(tk.v)),
   }, 0)
end

function P:peek(o)
   return self.toks[self.pos + (o or 0)]
end
function P:next()
   local t = self.toks[self.pos]
   self.pos = self.pos + 1
   return t
end
function P:iskw(w, o)
   local t = self.toks[self.pos + (o or 0)]
   return t.t == "kw" and t.v == w
end
function P:isop(w, o)
   local t = self.toks[self.pos + (o or 0)]
   return t.t == "op" and t.v == w
end
function P:acceptkw(w)
   if self:iskw(w) then
      self.pos = self.pos + 1
      return true
   end
   return nil
end
function P:acceptop(w)
   if self:isop(w) then
      self.pos = self.pos + 1
      return true
   end
   return nil
end
function P:expectkw(w)
   if not self:acceptkw(w) then
      perr(self, "expected '" .. w .. "'")
   end
end
function P:expectop(w)
   if not self:acceptop(w) then
      perr(self, "expected '" .. w .. "'")
   end
end
function P:ident()
   local t = self.toks[self.pos]
   if t.t == "id" then
      self.pos = self.pos + 1
      return t.v, t.l
   end
   -- a few keywords double as identifiers in practice
   if t.t == "kw" and (t.v == "out" or t.v == "forward") then
      self.pos = self.pos + 1
      return t.v, t.v
   end
   perr(self, "expected identifier")
   return nil
end
function P:line()
   return self.toks[self.pos].line
end

-- Types
function P:parseType()
   if self:acceptkw "array" then
      local dims = {}
      if self:acceptop "[" then
         repeat
            local lo = self:parseExpr()
            self:expectop ".."
            local hi = self:parseExpr()
            dims[#dims + 1] = { lo = lo, hi = hi }
         until not self:acceptop ","
         self:expectop "]"
      else
         dims[1] = { dynamic = true }
      end
      self:expectkw "of"
      local el = self:parseType()
      for d = #dims, 1, -1 do
         el = { k = "array", lo = dims[d].lo, hi = dims[d].hi, dynamic = dims[d].dynamic, el = el }
      end
      return el
   end
   local name, l = self:ident()
   return { k = "named", name = name, l = l }
end

-- Expressions
local BINPREC = {
   ["="] = 1,
   ["<>"] = 1,
   ["<"] = 1,
   [">"] = 1,
   ["<="] = 1,
   [">="] = 1,
   ["in"] = 1,
   ["+"] = 2,
   ["-"] = 2,
   ["or"] = 2,
   ["xor"] = 2,
   ["*"] = 3,
   ["/"] = 3,
   ["div"] = 3,
   ["mod"] = 3,
   ["and"] = 3,
   ["shl"] = 3,
   ["shr"] = 3,
}
function P:binop()
   local t = self.toks[self.pos]
   if (t.t == "op" or t.t == "kw") and BINPREC[t.v] then
      return t.v, BINPREC[t.v]
   end
   return nil
end

function P:parseExpr(minprec)
   minprec = minprec or 1
   local lhs = self:parseUnary()
   while true do
      local op, prec = self:binop()
      if not op or prec < minprec then
         break
      end
      self.pos = self.pos + 1
      local rhs = self:parseExpr(prec + 1)
      lhs = { k = "bin", op = op, a = lhs, b = rhs, line = lhs.line }
   end
   return lhs
end

function P:parseUnary()
   local line = self:line()
   if self:acceptkw "not" then
      return { k = "un", op = "not", a = self:parseUnary(), line = line }
   end
   if self:acceptop "-" then
      return { k = "un", op = "-", a = self:parseUnary(), line = line }
   end
   if self:acceptop "+" then
      return self:parseUnary()
   end
   if self:acceptop "@" then
      return { k = "un", op = "@", a = self:parseUnary(), line = line }
   end
   return self:parsePostfix(self:parsePrimary())
end

function P:parsePrimary()
   local t = self:peek()
   local line = t.line
   if t.t == "num" then
      self:next()
      return { k = "num", v = t.v, float = t.float, line = line }
   end
   if t.t == "str" then
      self:next()
      return { k = "str", v = t.v, line = line }
   end
   if t.t == "kw" and t.v == "nil" then
      self:next()
      return { k = "nil", line = line }
   end
   if self:acceptop "(" then
      local e = self:parseExpr()
      if self:acceptop ":=" then
         e = { k = "assignexpr", lhs = e, rhs = self:parseExpr(), line = line }
      end
      self:expectop ")"
      return { k = "paren", e = e, line = line }
   end
   if self:acceptop "[" then
      local items = {}
      if not self:isop "]" then
         repeat
            items[#items + 1] = self:parseExpr()
         until not self:acceptop ","
      end
      self:expectop "]"
      return { k = "set", items = items, line = line }
   end
   if t.t == "kw" and t.v == "array" then
      perr(self, "array literal unsupported")
   end
   local name, l = self:ident()
   return { k = "id", name = name, l = l, line = line }
end

function P:parsePostfix(e)
   while true do
      local line = self:line()
      if self:acceptop "." then
         local name, l = self:ident()
         e = { k = "field", obj = e, name = name, l = l, line = line }
      elseif self:acceptop "[" then
         local idx = {}
         repeat
            idx[#idx + 1] = self:parseExpr()
         until not self:acceptop ","
         self:expectop "]"
         for _, ix in ipairs(idx) do
            e = { k = "index", obj = e, idx = ix, line = line }
         end
      elseif self:isop "(" then
         self:next()
         local args = {}
         -- The original's compiler accepts arguments separated by whitespace
         -- alone ("1 1300"); so do we.
         while not self:isop ")" do
            args[#args + 1] = self:parseExpr()
            if not self:acceptop "," and not self:isop ")" then
               self.sloppyArgs = (self.sloppyArgs or 0) + 1
            end
         end
         self:expectop ")"
         e = { k = "call", fn = e, args = args, line = line }
      elseif self:acceptop "^" then
         e = { k = "deref", obj = e, line = line }
      else
         return e
      end
   end
end

-- Declarations
function P:parseParams()
   local params = {}
   if not self:acceptop "(" then
      return params
   end
   if self:acceptop ")" then
      return params
   end
   repeat
      local mode = "val"
      if self:acceptkw "var" then
         mode = "var"
      elseif self:acceptkw "const" then
         mode = "const"
      elseif self:acceptkw "out" then
         mode = "var"
      end
      local names = {}
      repeat
         local n, l = self:ident()
         names[#names + 1] = { name = n, l = l }
      until not self:acceptop ","
      local ty
      if self:acceptop ":" then
         ty = self:parseType()
      end
      local def
      if self:acceptop "=" then
         def = self:parseExpr()
      end
      for _, nm in ipairs(names) do
         params[#params + 1] = { name = nm.name, l = nm.l, mode = mode, type = ty, default = def }
      end
   until not self:acceptop ";"
   self:expectop ")"
   return params
end

function P:parseRoutine(kind)
   local line = self:line()
   local name, l
   if self:acceptop ":=" then
      name, l = ":=", "__assign"
   else
      name, l = self:ident()
   end
   local params = self:parseParams()
   local ret
   if kind == "function" then
      if self:acceptop ":" then
         ret = self:parseType()
      end
   end
   self:acceptop ";"
   local r =
      { k = "routine", kind = kind, name = name, l = l, params = params, ret = ret, line = line }
   if self:acceptkw "forward" then
      self:acceptop ";"
      r.forward = true
      return r
   end
   -- optional pre-begin declaration sections
   local pre = {}
   while true do
      if self:iskw "var" then
         self:next()
         while self:peek().t == "id" do
            pre[#pre + 1] = self:parseVarDecl "var"
            self:acceptop ";"
         end
      elseif self:iskw "const" then
         self:next()
         while self:peek().t == "id" do
            pre[#pre + 1] = self:parseConstDecl()
            self:acceptop ";"
         end
      elseif self:iskw "procedure" or self:iskw "function" then
         local k = self:next().v
         pre[#pre + 1] = self:parseRoutine(k)
      else
         break
      end
   end
   if not self:iskw "begin" then
      -- declaration only (method prototype)
      r.proto = true
      return r
   end
   self:expectkw "begin"
   local body = self:parseStmtList { ["end"] = true }
   self:expectkw "end"
   self:acceptop ";"
   for i = #pre, 1, -1 do
      table.insert(body, 1, pre[i])
   end
   r.body = body
   r.endline = self.toks[self.pos - 1].line
   return r
end

function P:parseVarDecl(kind)
   local line = self:line()
   local names = {}
   repeat
      local n, l = self:ident()
      names[#names + 1] = { name = n, l = l }
   until not self:acceptop ","
   local ty, init
   if self:acceptop ":" then
      ty = self:parseType()
   end
   if self:acceptop "=" or self:acceptop ":=" then
      init = self:parseExpr()
   end
   -- The original takes `var x = x := e`, a declaration assigning its own
   -- variable as its value, as `var x = e`.
   if
      init
      and init.k == "id"
      and #names == 1
      and string.lower(init.name) == string.lower(names[1].name)
      and self:acceptop ":="
   then
      init = self:parseExpr()
   end
   return {
      k = kind == "global" and "global" or "var",
      names = names,
      type = ty,
      init = init,
      line = line,
   }
end

function P:parseConstDecl()
   local line = self:line()
   local name, l = self:ident()
   local ty
   if self:acceptop ":" then
      ty = self:parseType()
   end
   self:expectop "="
   local e = self:parseExpr()
   return { k = "const", name = name, l = l, type = ty, e = e, line = line }
end

function P:parseClass(name, l, line)
   local cls =
      { k = "class", name = name, l = l, fields = {}, methods = {}, consts = {}, line = line }
   if self:acceptop "(" then
      local _, pl = self:ident()
      cls.parent = pl
      self:expectop ")"
   end
   while not self:iskw "end" do
      if self:acceptkw "private" or self:acceptkw "public" or self:acceptkw "protected" then
      elseif
         self:iskw "procedure"
         or self:iskw "function"
         or self:iskw "constructor"
         or self:iskw "destructor"
      then
         local k = self:next().v
         local r = self:parseRoutine(k == "function" and "function" or "procedure")
         r.method = k
         cls.methods[#cls.methods + 1] = r
      elseif self:acceptkw "const" then
         cls.consts[#cls.consts + 1] = self:parseConstDecl()
         self:acceptop ";"
      elseif self:acceptkw "var" then
      elseif self:peek().t == "id" then
         local d = self:parseVarDecl "var"
         self:acceptop ";"
         cls.fields[#cls.fields + 1] = d
      elseif self:acceptop ";" then
      else
         perr(self, "unexpected in class")
      end
   end
   self:expectkw "end"
   self:acceptop ";"
   return cls
end

function P:parseTypeDecl()
   local line = self:line()
   local name, l = self:ident()
   self:expectop "="
   if self:acceptkw "class" then
      return self:parseClass(name, l, line)
   end
   local ty = self:parseType()
   self:acceptop ";"
   return { k = "typealias", name = name, l = l, type = ty, line = line }
end

-- Statements
-- "for [MAIN]i := ..." / "while [MAIN]x < y": a loop's label, which
-- "break(MAIN)" and "continue(MAIN)" name to leave or go on with an outer
-- loop.
function P:loopLabel()
   if self:isop "[" and self:peek(1).t == "id" and self:isop("]", 2) then
      local l = self:peek(1).l
      self.pos = self.pos + 3
      return l
   end
   return nil
end
function P:jumpLabel()
   if self:isop "(" and self:peek(1).t == "id" and self:isop(")", 2) then
      local l = self:peek(1).l
      self.pos = self.pos + 3
      return l
   end
   return nil
end
function P:parseStmtList(terms)
   local list = {}
   while true do
      local t = self:peek()
      if t.t == "eof" then
         break
      end
      if t.t == "kw" and terms[t.v] then
         break
      end
      if self:acceptop ";" then
      else
         local s = self:parseStmt()
         if s then
            list[#list + 1] = s
         end
         if not self:acceptop ";" then
            local t2 = self:peek()
            if not (t2.t == "kw" and terms[t2.v]) and t2.t ~= "eof" then
               -- The script language tolerates a missing ';' before some keywords
               if not (t2.t == "kw" and (t2.v == "else")) then
                  -- allow continuing; strict Pascal would fail here
               end
            end
         end
      end
   end
   return list
end

function P:parseBlockOrStmt()
   if self:iskw "begin" then
      self:next()
      local body = self:parseStmtList { ["end"] = true }
      self:expectkw "end"
      return { k = "block", body = body }
   end
   if self:isop ";" then
      return { k = "block", body = {} }
   end
   local s = self:parseStmt()
   return s or { k = "block", body = {} }
end

function P:parseStmt()
   local t = self:peek()
   local line = t.line
   if t.t == "kw" then
      local v = t.v
      if v == "begin" then
         return self:parseBlockOrStmt()
      elseif v == "var" then
         self:next()
         local d = self:parseVarDecl "var"
         return d
      elseif v == "const" then
         self:next()
         return self:parseConstDecl()
      elseif v == "procedure" or v == "function" then
         self:next()
         return self:parseRoutine(v)
      elseif v == "if" then
         self:next()
         local cond = self:parseExpr()
         self:expectkw "then"
         local th, el
         if self:iskw "else" then
            th = { k = "block", body = {} }
         else
            th = self:parseBlockOrStmt()
         end
         if self:acceptkw "else" then
            if self:isop ";" or self:iskw "end" then
               el = { k = "block", body = {} }
            else
               el = self:parseBlockOrStmt()
            end
         end
         return { k = "if", cond = cond, th = th, el = el, line = line }
      elseif v == "for" then
         self:next()
         local label = self:loopLabel()
         local var = self:parsePostfix(self:parsePrimary())
         self:expectop ":="
         local a = self:parseExpr()
         local down = false
         if self:acceptkw "downto" then
            down = true
         else
            self:expectkw "to"
         end
         local b = self:parseExpr()
         self:expectkw "do"
         local body = self:parseBlockOrStmt()
         return {
            k = "for",
            var = var,
            a = a,
            b = b,
            down = down,
            body = body,
            label = label,
            line = line,
         }
      elseif v == "while" then
         self:next()
         local label = self:loopLabel()
         local cond = self:parseExpr()
         self:expectkw "do"
         return {
            k = "while",
            cond = cond,
            body = self:parseBlockOrStmt(),
            label = label,
            line = line,
         }
      elseif v == "repeat" then
         self:next()
         local body = self:parseStmtList { ["until"] = true }
         self:expectkw "until"
         return { k = "repeat", body = body, cond = self:parseExpr(), line = line }
      elseif v == "case" then
         self:next()
         local e = self:parseExpr()
         self:expectkw "of"
         local arms, el = {}, nil
         while not self:iskw "end" do
            if self:acceptkw "else" then
               el = self:parseStmtList { ["end"] = true }
               break
            end
            local labels = {}
            repeat
               local a = self:parseExpr()
               if self:acceptop ".." then
                  labels[#labels + 1] = { lo = a, hi = self:parseExpr() }
               else
                  labels[#labels + 1] = { v = a }
               end
            until not self:acceptop ","
            self:expectop ":"
            local s = self:parseBlockOrStmt()
            arms[#arms + 1] = { labels = labels, body = s }
            self:acceptop ";"
         end
         self:expectkw "end"
         return { k = "case", e = e, arms = arms, el = el, line = line }
      elseif v == "exit" then
         self:next()
         local e
         if self:acceptop "(" then
            if not self:isop ")" then
               e = self:parseExpr()
            end
            self:expectop ")"
         end
         return { k = "exit", e = e, line = line }
      elseif v == "break" or v == "continue" then
         self:next()
         return { k = v, label = self:jumpLabel(), line = line }
      elseif v == "global" then
         self:next()
         return self:parseVarDecl "global"
      elseif v == "type" then
         self:next()
         return self:parseTypeDecl()
      end
      perr(self, "unexpected keyword")
   end
   if t.t == "id" and t.l == "args" and self:peek(1).t == "id" and self:isop(":", 2) then
      self:next()
      local d = self:parseVarDecl "var"
      d.args = true
      return d
   end
   local lhs = self:parseUnary()
   if self:acceptop ":=" then
      return { k = "assign", lhs = lhs, rhs = self:parseExpr(), line = line }
   elseif self:isop "+=" or self:isop "-=" then
      local op = self:next().v:sub(1, 1)
      local rhs = self:parseExpr()
      return {
         k = "assign",
         lhs = lhs,
         rhs = { k = "bin", op = op, a = lhs, b = rhs, line = line },
         line = line,
      }
   end
   return { k = "callstmt", e = lhs, line = line }
end

-- Top level: a script is a mix of declarations and statements. Items that
-- fail to parse are recorded and skipped to the next top-level keyword.
function M.parse(src, fname, opts)
   local p = setmetatable({ toks = lex(src, fname), pos = 1, fname = fname }, P)
   local items, errors = {}, {}
   while p:peek().t ~= "eof" do
      local start = p.pos
      local ok, res = pcall(function()
         if p:acceptop ";" then
            return nil
         end
         if p:iskw "type" then
            p:next()
            return p:parseTypeDecl()
         end
         if p:iskw "procedure" or p:iskw "function" then
            local k = p:next().v
            return p:parseRoutine(k)
         end
         if p:iskw "global" then
            p:next()
            local d = p:parseVarDecl "global"
            p:acceptop ";"
            return d
         end
         if opts and opts.args and p:peek().t == "id" and p:peek().l == "args" then
            p:next()
            local d = p:parseVarDecl "var"
            p:acceptop ";"
            d.args = true
            return d
         end
         local s = p:parseStmt()
         p:acceptop ";"
         return s
      end)
      if ok then
         if res then
            res.top = true
            items[#items + 1] = res
         end
      else
         if type(res) ~= "table" then
            res = { msg = tostring(res) }
         end
         local tk = p.toks[start]
         errors[#errors + 1] = { msg = res.msg, line = tk.line }
         -- resync
         p.pos = math.max(p.pos, start + 1)
         while p:peek().t ~= "eof" do
            local t = p:peek()
            if
               t.t == "kw"
               and (t.v == "procedure" or t.v == "function" or t.v == "type" or t.v == "global")
            then
               local prev = p.toks[p.pos - 1]
               if not prev or prev.line < t.line then
                  break
               end
            end
            p.pos = p.pos + 1
         end
         items[#items + 1] =
            { k = "parseerror", line = tk.line, endline = p:peek().line, msg = res.msg }
      end
   end
   return items, errors, p.toks
end

function M.parseTokens(toks, fname)
   local p = setmetatable({ toks = toks, pos = 1, fname = fname }, P)
   local e = p:parseExpr()
   if p:peek().t ~= "eof" then
      perr(p, "trailing tokens")
   end
   return e
end

return M
