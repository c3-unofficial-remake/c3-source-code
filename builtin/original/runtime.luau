--!nonstrict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Runtime for the transpiled original scripts: language helpers and the engine
-- built-ins the original's data initializers call.
-- Integers and floats are both Lua numbers: the emitter's static types
-- decide where a float operation rounds to single precision.
local C3 = require "@lib/shared"

-- G and T, the scripts' globals and types, are set once they are transpiled.
local RT: { [string]: any } = {}
local B = {}
local SIGS = {} -- built-in signatures for the emitter: name -> { ret = }
RT.B, RT.SIGS = B, SIGS

local floor, ceil = math.floor, math.ceil
local band, bor, bxor = bit32.band, bit32.bor, bit32.bxor

-- numbers ----------------------------------------------------------------
local single = buffer.create(4)
local function f32(x)
   buffer.writef32(single, 0, x)
   return buffer.readf32(single, 0)
end
RT.f32 = f32

local function trunc(x)
   return x >= 0 and floor(x) or ceil(x)
end

-- A number whose type the emitter could not tell: a fraction means a float.
local function rounded(x)
   if x % 1 ~= 0 then
      return f32(x)
   end
   return x
end

-- Bitwise operators over 32 bits, signed as two's complement integers are.
local function signed(low, negative)
   if negative then
      return low - 4294967296
   end
   return low
end
function RT.band(a, b)
   return signed(band(a, b), a < 0 and b < 0)
end
function RT.bor(a, b)
   return signed(bor(a, b), a < 0 or b < 0)
end
function RT.bxor(a, b)
   return signed(bxor(a, b), (a < 0) ~= (b < 0))
end
function RT.shl(a, b)
   local low = bit32.lshift(a, b)
   if low >= 2147483648 then
      return low - 4294967296
   end
   return low
end
function RT.shr(a, b)
   return bit32.rshift(a, b)
end

local tostr
function RT.add(a, b)
   if type(a) == "string" or type(b) == "string" then
      return tostr(a) .. tostr(b)
   end
   return rounded(a + b)
end
function RT.sub(a, b)
   return rounded(a - b)
end
function RT.mul(a, b)
   return rounded(a * b)
end
function RT.idiv(a, b)
   if b == 0 then
      error("division by zero", 2)
   end
   return trunc(a / b)
end
function RT.imod(a, b)
   if b == 0 then
      error("division by zero", 2)
   end
   return math.fmod(a, b)
end
function RT.dand(a, b)
   if type(a) == "boolean" or type(b) == "boolean" then
      return (a and true or false) and (b and true or false)
   end
   return RT.band(a, b)
end
function RT.dor(a, b)
   if type(a) == "boolean" or type(b) == "boolean" then
      return not not (a or b)
   end
   return RT.bor(a, b)
end
function RT.lnot(a)
   if type(a) == "boolean" then
      return not a
   end
   return -1 - a
end
function RT.toint(x)
   if type(x) == "boolean" then
      return x and 1 or 0
   end
   if type(x) == "number" then
      return trunc(x)
   end
   if type(x) == "table" then
      return x
   end
   return 0
end
function RT.tofloat(x)
   return x
end
function RT.tobool(x)
   if type(x) == "number" then
      return x ~= 0
   end
   return x and true or false
end
function RT.tobyte(x)
   return band(RT.toint(x), 255)
end
function RT.objcast(p)
   return p
end
function RT.noop() end
function RT.inset(v, set)
   for _, x in ipairs(set) do
      if x == v then
         return true
      end
   end
   return false
end

-- The original's FloatToStr: 15 significant digits, fixed notation unless
-- the exponent is very large or small.
local function fmtfloat(x)
   if x ~= x then
      return "NAN"
   end
   if x == math.huge then
      return "INF"
   end
   if x == -math.huge then
      return "-INF"
   end
   if x == 0 then
      return "0"
   end
   local sign, int, frac, exp =
      string.match(string.format("%.14e", x), "^(%-?)(%d)%.(%d+)e([%+%-]%d+)$")
   exp = tonumber(exp)
   local digits = string.gsub(int .. frac, "0+$", "")
   if exp >= 15 or exp < -5 then
      local mantissa = string.sub(digits, 1, 1)
      if #digits > 1 then
         mantissa = mantissa .. "." .. string.sub(digits, 2)
      end
      return sign
         .. mantissa
         .. "E"
         .. (exp < 0 and "-" or "+")
         .. string.format("%d", math.abs(exp))
   end
   if exp >= 0 then
      local whole = string.sub(digits, 1, exp + 1)
      if #whole < exp + 1 then
         whole = whole .. string.rep("0", exp + 1 - #whole)
      end
      local fraction = string.sub(digits, exp + 2)
      return sign .. whole .. (fraction ~= "" and ("." .. fraction) or "")
   end
   return sign .. "0." .. string.rep("0", -exp - 1) .. digits
end
RT.fmtfloat = fmtfloat

tostr = function(v)
   local t = type(v)
   if t == "string" then
      return v
   end
   if t == "number" then
      return fmtfloat(v)
   end
   if t == "boolean" then
      return v and "True" or "False"
   end
   return tostring(v)
end
RT.tostr = tostr

-- strings ----------------------------------------------------------------
function RT.sidx(s, i)
   return string.sub(s, i, i)
end
function RT.idx(o, i)
   if type(o) == "string" then
      return string.sub(o, i, i)
   end
   return o[i]
end
function RT.sset(s, i, c)
   if i > #s then
      s = s .. string.rep(" ", i - #s)
   end
   return string.sub(s, 1, i - 1) .. string.sub(c, 1, 1) .. string.sub(s, i + 1)
end
function RT.length(v)
   if type(v) == "string" or type(v) == "table" then
      return #v
   end
   return 0
end

-- aggregates ---------------------------------------------------------------
-- A record or a static array is a table that creates its fields on first
-- read from its descriptor.
local SCALAR_DEFAULT = { i = 0, f = 0, b = false, s = "", p = 0, u = 0 }

-- An index past a static array's bounds reads a default and keeps no
-- write, as the original runs it: a mod's data may hold more than the
-- scripts size for, as the 16-player mod's ship of the line has more shot
-- points than the custom object points' array holds. Each script line
-- that does it is logged once.
local new
local overrun: { [string]: boolean } = {}
local function past(desc, k, where)
   -- The position error gives the script line, as an error raised there would name it.
   local site = string.match(tostring(where), "^(.-):%s*$") or "?"
   if overrun[site] then
      return
   end
   overrun[site] = true
   local of = if type(desc.el) == "table" and desc.el.name then " of " .. desc.el.name else ""
   -- A stage with no warnings to give its host fails on it instead.
   local warn = C3.warn or function(message: string)
      error(message, 0)
   end
   warn(
      site
         .. ": array"
         .. of
         .. " index "
         .. tostring(k)
         .. " past its bounds ["
         .. desc.lo
         .. ".."
         .. desc.hi
         .. "]: the read gives a default, a write is dropped"
   )
end
local function makeIndex(desc)
   return function(t, k)
      local fd
      if desc.isarr then
         fd = desc.el
         if k < desc.lo or k > desc.hi then
            past(desc, k, select(2, pcall(error, "", 3)))
            return new(fd)
         end
      else
         fd = desc.f[k]
         if fd == nil then
            return nil
         end
         local d = desc.def[k]
         if d ~= nil then
            return d
         end
      end
      if type(fd) == "string" then
         return SCALAR_DEFAULT[fd]
      end
      local v = new(fd)
      rawset(t, k, v)
      return v
   end
end

function RT.rec(name)
   local d = { name = name, f = {}, def = {}, m = {}, isarr = false }
   d.mt = { __index = makeIndex(d), __desc = d }
   return d
end
function RT.setfields(d, f, def)
   d.f = f
   d.def = def
   -- A field or method named at run time comes lowered: the scripts' names
   -- are case-insensitive.
   d.spelled = {}
   for name in pairs(f) do
      d.spelled[string.lower(name)] = name
   end
end
function RT.arr(lo, hi)
   local d = { lo = lo, hi = hi, isarr = true }
   d.mt = { __index = makeIndex(d), __desc = d }
   return d
end

new = function(desc)
   if type(desc) == "string" then
      return SCALAR_DEFAULT[desc]
   end
   local o = setmetatable({}, desc.mt)
   if desc.ctor then
      desc.ctor(o)
   end
   return o
end
RT.new = new

local function copy(v)
   if type(v) ~= "table" then
      return v
   end
   local t = setmetatable({}, getmetatable(v))
   for k, x in next, v do
      if type(x) == "table" then
         x = copy(x)
      end
      rawset(t, k, x)
   end
   return t
end
RT.copy = copy

function RT.copyinto(dst, src)
   if dst == src or type(dst) ~= "table" then
      return
   end
   for k in next, dst do
      rawset(dst, k, nil)
   end
   if type(src) ~= "table" then
      return
   end
   for k, x in next, src do
      if type(x) == "table" then
         x = copy(x)
      end
      rawset(dst, k, x)
   end
end

function RT.dfield(o, k)
   if type(o) ~= "table" then
      error("field ." .. k .. " of a value that is no record", 2)
   end
   local mt = getmetatable(o)
   local spelled = mt and mt.__desc and mt.__desc.spelled
   return o[spelled and spelled[k] or k]
end

function RT.callm(o, name, ...)
   local mt = type(o) == "table" and getmetatable(o)
   local m
   for spelled, method in pairs(mt and mt.__desc and mt.__desc.m or {}) do
      if string.lower(spelled) == name then
         m = method
         break
      end
   end
   if not m then
      error("no method " .. name, 2)
   end
   return m(o, ...)
end

function RT.notranspiled(message)
   error("not transpiled: " .. message, 2)
end
function RT.parseerror(message)
   error("parse error: " .. message, 2)
end

-- A top-level statement, so an error names where it is.
function RT.top(where, statement)
   local ok, message = pcall(statement)
   if not ok then
      error(where .. ": " .. tostring(message), 0)
   end
end

-- Lists the scripts build on raw memory (GetMem, pointer arithmetic):
-- the items live in a plain array in the raw field __items, which RT.copy
-- deep-copies, so record value semantics hold.
function RT.lists(T)
   local function items(self)
      local list = rawget(self, "__items")
      if not list then
         list = {}
         rawset(self, "__items", list)
      end
      return list
   end
   for _, desc in ipairs { T.TIntegerList, T.TPtrList } do
      local m = desc.m
      m.Create = function(self)
         items(self)
      end
      m.Destroy = function(self)
         rawset(self, "__items", {})
      end
      m.Clear = m.Destroy
      m.Flush = m.Destroy
      m.GetCount = function(self)
         return #items(self)
      end
      m.SetCount = function(self, n)
         local list = items(self)
         while #list > n do
            list[#list] = nil
         end
         while #list < n do
            list[#list + 1] = 0
         end
      end
      m.Get = function(self, i)
         return items(self)[i + 1] or 0
      end
      m.GetPointer = m.Get
      m.Set = function(self, i, v)
         local list = items(self)
         if i >= 0 and i < #list then
            list[i + 1] = v
         end
      end
      m.Add = function(self, v)
         local list = items(self)
         list[#list + 1] = v
         return #list - 1
      end
      m.AddNull = function(self)
         return m.Add(self, 0)
      end
      m.IndexOf = function(self, v)
         return (table.find(items(self), v) or 0) - 1
      end
      m.Delete = function(self, i)
         local list = items(self)
         if i >= 0 and i < #list then
            table.remove(list, i + 1)
         end
      end
      m.Remove = function(self, v)
         local i = m.IndexOf(self, v)
         if i >= 0 then
            m.Delete(self, i)
         end
      end
      m.Insert = function(self, i, v)
         table.insert(items(self), i + 1, v)
      end
      m.Exchange = function(self, a, b)
         local list = items(self)
         list[a + 1], list[b + 1] = list[b + 1], list[a + 1]
      end
      m.Reverse = function(self)
         local list = items(self)
         local n = #list
         for i = 1, n // 2 do
            list[i], list[n - i + 1] = list[n - i + 1], list[i]
         end
      end
      m.Assign = function(self, source)
         rawset(self, "__items", copy(items(source)))
      end
      m.__assign = m.Assign
      desc.ctor = m.Create
   end
   -- The grid lists write their items through raw memory: here they hold
   -- them as a list does, and keep the counts and masks by material and
   -- player that their own Add and Remove keep.
   local grid = T.TGridList.m
   grid.GetCount = function(self)
      return #items(self)
   end
   grid.SetCount = function(self, n)
      local list = items(self)
      while #list > n do
         list[#list] = nil
      end
      while #list < n do
         list[#list + 1] = 0
      end
   end
   grid.Flush = function(self)
      rawset(self, "__items", {})
   end
   grid.Clear = grid.Flush
   grid.Get = function(self, i)
      return items(self)[i + 1] or 0
   end
   grid.Set = function(self, v, i)
      local list = items(self)
      if i >= 0 and i < #list then
         list[i + 1] = v
         return true
      end
      return false
   end
   grid.AddNull = function(self)
      local list = items(self)
      list[#list + 1] = 0
      return #list - 1
   end
   grid.Add = function(self, handle, mat, pl)
      local list = items(self)
      list[#list + 1] = handle
      if self.fMatCount[mat] == 0 then
         self.fMask = bit32.bor(self.fMask, bit32.lshift(1, mat))
      end
      if self.fPlCount[pl] == 0 then
         self.fPlMask = bit32.bor(self.fPlMask, bit32.lshift(1, pl))
      end
      self.fMatCount[mat] = self.fMatCount[mat] + 1
      self.fPlCount[pl] = self.fPlCount[pl] + 1
      return #list - 1
   end
   grid.IndexOf = function(self, v)
      return (table.find(items(self), v) or 0) - 1
   end
   grid.Delete = function(self, i)
      local list = items(self)
      if i >= 0 and i < #list then
         table.remove(list, i + 1)
      end
   end
   grid.Exchange = function(self, a, b)
      local list = items(self)
      if a ~= b and a >= 0 and a < #list and b >= 0 and b < #list then
         list[a + 1], list[b + 1] = list[b + 1], list[a + 1]
      end
   end
   grid.Move = function(self, from, to)
      local list = items(self)
      if from ~= to and from >= 0 and from < #list and to >= 0 and to < #list then
         table.insert(list, to + 1, table.remove(list, from + 1))
      end
   end
end

-- built-ins ----------------------------------------------------------------
local function impl(name, ret, fn)
   SIGS[string.lower(name)] = { ret = ret, name = name }
   B[name] = fn
end

local function unsupportedBuiltin(name)
   return "the original's scripts call the engine built-in '"
      .. name
      .. "', which has no implementation"
end

-- Engine built-ins the initializers call that only drive the original
-- editor (rendering, sound, network, GUI, the live objects' animation and
-- collision): each returns the value named here. Any other built-in the
-- scripts reach is an error, so a patched original cannot change the data
-- unnoticed.
local INERT =
   { SteamwrapIsLoaded = false, SteamwrapIsSteamRunning = false, IsLanPublicServerMode = false }
for name in
   string.gmatch(
      [[
  GameObjectEffectBehaviourByHandle GameObjectMakeUniqId GameObjectMySwitchToTreeAnimationCycles
  GameObjectRootSetupIdentityRecTransformationByHandle GetAppSaveDirectoryPath
  GetGameObjectCustomBoundingAABBByHandle GetGameObjectEndFrameByHandle GetGameObjectMyPositionX
  GetGameObjectMyPositionY GetGameObjectMyPositionZ GetGameObjectPlayerHandleByHandle GetGameObjectStartFrameByHandle
  GetGameObjectSTOHandleByHandle GetGameObjectUniqueIdByHandle GetGUIFontCharOffsetX GetGUIFontCharWidth
  GetHardwareRAMInfo GetHighlightRenderSettings GetLanMode GetMapHeight GetMapWidth GetPlayerIndexByHandle
  GetPlayerStateMachineHandle GetProgressingPauseMode GetProjectModeInt GetProjectOptionAsString
  GetRecordManagerGameMode GetUserProfileStateMachineHandle GUIMiniMapExcludePlayersClear GUIMiniMapIncludePlayersAdd
  GUIMiniMapIncludePlayersClear LanSetCustErrHandler LanSetNoDelayOption LanSetSendDataThreadEnabled
  ModLibraryGetCount ParserFree ParserLoadFromFile ParserSelectUser QueryMachineCustomQueriesClear QueryMachineDestroy
  QueryMachineGetQueriesHandle QueryMachineQueriesClear ReallocMem ResetGameObjectPrevStatesTagByHandle
  SetAbsSoundManagerListenerAsObject SetBehaviourIntProperty SetClipCursor SetDateTimeManagerEnabled
  SetGameManagerSelectionSettings SetGameObjectCIAvoidPointMaxAngleByHandle SetGameObjectCIBuildExtPointsByHandle
  SetGameObjectCIDeltaStepByHandle SetGameObjectCIDistExtPointEpsilonByHandle SetGameObjectCIEpsilonAngleByHandle
  SetGameObjectCIEpsilonMoveByHandle SetGameObjectCIEpsilonShiftByHandle SetGameObjectCIMaxCollideCounterByHandle
  SetGameObjectCIMaxDistKoefByHandle SetGameObjectCIMaxProcessObjectByHandle SetGameObjectCIMovableByHandle
  SetGameObjectCIRotationSpeedByHandle SetGameObjectCIStuckAngleByHandle SetGameObjectCollisionDetectionByHandle
  SetGameObjectCollisionInertiaByHandle
  SetGameObjectCustomBoundingAABBByHandle SetGameObjectDeferredFrameBlendByHandle SetGameObjectMaxFrameBlendByHandle
  SetGameObjectMinFrameBlendByHandle SetGameObjectMyAnimationControlerEnabled SetGameObjectMyAnimationCyclesMode
  SetGameObjectMyAnimationMode SetGameObjectMyCollisionDetection SetGameObjectMyCurrentFrame
  SetGameObjectMyOnStateDirectionReached SetGameObjectMyOnStateDistanceToPoint SetGameObjectMyOnStateEndCyclesReached
  SetGameObjectMyOnStateEndFrameReached SetGameObjectMyOnStateEndPointReached SetGameObjectMyPlayableObject
  SetGameObjectMyStatesTag SetGameObjectMyStatesTagForceUpdate
  SetGameObjectMyTargetRotatingMode SetGameObjectMyEpsilonDistance SetGameObjectMyEpsilonAngle
  SetGameObjectMyTrackPointTurnStep SetGameObjectMyTrackPointSkipPoints SetGameObjectMyOnStatePointChanged
  SetGameObjectMyTrackPointUseAnimationCycles SetGameObjectOnStateDestroyByHandle SetGameObjectPickedByHandle
  SetGameObjectSTOHandleByHandle SetGameObjectTrackPointOnStatePresetSwitchReached SetGameObjectUseIdentityMatrix
  SetHighlightRenderSettings SetMapUseUniqNullIndex SetPatternPlayerName SetProjectOptionAsFloat
  SetProjectOptionAsString SetRecordGroupEnabled SetSoundManagerMuteMode SetStretchBrushUseGrid
  SetTerrainBordersEnabled SetTerrainColorMode SetTerrainRayCastPrecison SetTimeSpeedFactor SetTrackPointAddTraceDist
  SetUseSoundManagerListenerAsCamera SetUseSoundManagerListenerAsObject SetUseZLib StateMachineExecuteState
  StateMachineGlobalVariablesLoadFromParser StateMachineGlobalVariablesLoadFromStack
  StateMachineGlobalVariablesSaveToParser StateMachineGlobalVariablesSaveToStack TopologyCreate TopologySetBufferSize
  TopologySetConnectionRadius TopologySetPathPriority TopologySetPosSearchRadius TopologySetTopologyPriority
  UserSaveProfileExt GetGameObjectLibMaterialByHandle GetLibMaterialTextureFormat SetGameObjectUniform4fByHandle
  TopologyGetZoneBufferByIndex TopologyGetZoneIndex]],
      "%S+"
   )
do
   INERT[name] = 0
end
for name in pairs(INERT) do
   SIGS[string.lower(name)] = { name = name }
end

setmetatable(B, {
   __index = function(_, name)
      local value = INERT[name]
      if value == nil then
         error(unsupportedBuiltin(name), 2)
      end
      local function inert()
         return value
      end
      rawset(B, name, inert)
      return inert
   end,
})

-- strings
impl("IntToStr", "str", function(i)
   return tostr(RT.toint(i))
end)
impl("FloatToStr", "str", function(x)
   return fmtfloat(f32(x))
end)
impl("BoolToStr", "str", function(b)
   return b and "True" or "False"
end)
local function integer(text, default)
   local value = tonumber(text)
   if value and value % 1 == 0 then
      return value
   end
   return default
end
impl("StrToInt", "int", function(s)
   return integer(s, 0)
end)
impl("StrToIntDef", "int", integer)
impl("StrToFloat", "float", function(s)
   return f32(tonumber(s) or 0)
end)
impl("StrExists", "bool", function(s, sub)
   return string.find(s, sub, 1, true) ~= nil
end)
impl("StrLength", "int", function(s)
   return #s
end)
impl("SubStr", "str", function(s, i, n)
   return string.sub(s, i, i + n - 1)
end)
impl("Copy", "str", function(s, i, n)
   return string.sub(s, i, i + (n or #s) - 1)
end)
impl("Pos", "int", function(sub, s)
   return string.find(s, sub, 1, true) or 0
end)
-- A Char parameter arrives as a one-character string or as its code, as
-- the constant for the dot character does.
local function char(c)
   if type(c) == "number" then
      return c ~= 0 and string.char(c) or nil
   end
   return c
end
local function split(s, delimiter, quote)
   delimiter, quote = char(delimiter), char(quote)
   local parts, current, quoted = {}, {}, false
   for i = 1, #s do
      local c = string.sub(s, i, i)
      if quote and c == quote then
         quoted = not quoted
      elseif c == delimiter and not quoted then
         parts[#parts + 1] = table.concat(current)
         current = {}
      else
         current[#current + 1] = c
      end
   end
   parts[#parts + 1] = table.concat(current)
   return parts
end
impl("GetDelimiterStringCount", "int", function(s, delimiter, quote)
   return #split(s, delimiter, quote)
end)
impl("GetDelimiterStringByIndex", "str", function(s, delimiter, quote, i)
   return split(s, delimiter, quote)[i + 1] or ""
end)
impl("IsDelimiterCharExists", "bool", function(s, delimiter)
   return string.find(s, char(delimiter), 1, true) ~= nil
end)
impl("StrPosEx", "int", function(sub, s, from)
   return string.find(s, sub, from or 1, true) or 0
end)
impl("StrPos", "int", function(sub, s)
   return string.find(s, sub, 1, true) or 0
end)
impl("LowerCase", "str", string.lower)
impl("UpperCase", "str", string.upper)
impl("Trim", "str", function(s)
   return (string.gsub(string.gsub(s, "^%s+", ""), "%s+$", ""))
end)
impl("Chr", "str", function(n)
   return string.char(band(n, 255))
end)
impl("Ord", "int", function(s)
   return string.byte(s, 1) or 0
end)
impl("SameText", "bool", function(a, b)
   return string.lower(a) == string.lower(b)
end)
impl("StrReplace", "str", function(s, a, b)
   return (string.gsub(s, (string.gsub(a, "%p", "%%%0")), (string.gsub(b, "%%", "%%%%"))))
end)
-- math
impl("Round", "int", function(x)
   -- half to even, as the original's Round
   local whole = floor(x)
   local fraction = x - whole
   if fraction > 0.5 or (fraction == 0.5 and whole % 2 == 1) then
      whole = whole + 1
   end
   return whole
end)
impl("Trunc", "int", trunc)
impl("Floor", "int", floor)
impl("Ceil", "int", ceil)
impl("Frac", "float", function(x)
   return f32(x - trunc(x))
end)
impl("Abs", nil, math.abs)
impl("Sqrt", "float", function(x)
   return f32(math.sqrt(x))
end)
impl("Sqr", nil, function(x)
   return rounded(x * x)
end)
impl("Sin", "float", function(x)
   return f32(math.sin(x))
end)
impl("Cos", "float", function(x)
   return f32(math.cos(x))
end)
impl("ArcTan2", "float", function(y, x)
   return f32(math.atan2(y, x))
end)
impl("Power", "float", function(a, b)
   return f32(a ^ b)
end)
impl("Exp", "float", function(a)
   return f32(math.exp(a))
end)
impl("Ln", "float", function(a)
   return f32(math.log(a))
end)
impl("Clamp", nil, math.clamp)
impl("Min", nil, math.min)
impl("Max", nil, math.max)
impl("Pi", "float", function()
   return f32(math.pi)
end)
-- The initializers draw only for the editor's temporary objects.
-- What Random returns: 0 unless a caller pins it (statemachine.luau).
RT.random = 0
impl("Random", "int", function()
   return RT.random
end)
impl("RandomExt", "float", function()
   return 0
end)
-- The initializers log what the editor lacks (a profile, Steam); none of it
-- reaches the data.
impl("Log", nil, function() end)
impl("ErrorLog", nil, function() end)

impl("IsFileExists", "bool", function(path)
   return C3.read(path) ~= nil
end)
impl("IsEditor", "bool", function()
   return true
end)
impl("IsEngine", "bool", function()
   return false
end)
impl("GetCurrentTime", "float", function()
   return 0
end)
impl("GetGameTime", "float", function()
   return 0
end)
-- What the editor reports of its compiled state machines; only its own
-- version line reads it.
impl("StateMachineLibraryCodeMD5Checksum", "str", function()
   return ""
end)

-- Parser tree --------------------------------------------------------------
-- A node is { key, value, children, parent, handle }: the original
-- addresses nodes by integer handle and finds keys without regard to case.
-- A node searched by key keeps byKey, its first child of each lowered key.
local nodes = {}
local nextHandle = 1
local named = {}
local current = 0

local function mk(key, parent)
   local node = { key = key, children = {}, parent = parent, handle = nextHandle }
   nodes[nextHandle] = node
   nextHandle = nextHandle + 1
   return node
end
local function add(node, key)
   local child = mk(key, node)
   node.children[#node.children + 1] = child
   local byKey = node.byKey
   if byKey then
      key = string.lower(key)
      if not byKey[key] then
         byKey[key] = child
      end
   end
   return child
end

local function findChild(node, key)
   local byKey = node.byKey
   if not byKey then
      byKey = {}
      for _, child in ipairs(node.children) do
         local lower = string.lower(child.key)
         if not byKey[lower] then
            byKey[lower] = child
         end
      end
      node.byKey = byKey
   end
   return byKey[string.lower(key)]
end
local function childOrNew(node, key)
   return findChild(node, key) or add(node, key)
end
local function freeTree(node)
   nodes[node.handle] = nil
   for _, child in ipairs(node.children) do
      freeTree(child)
   end
end
local function attach(into, from)
   for _, child in ipairs(from.children) do
      local added = add(into, child.key)
      added.value = child.value
      attach(added, child)
   end
end
local function set(handle, key, value)
   local node = nodes[handle]
   if node then
      childOrNew(node, key).value = value
   end
end
local function valueOf(handle, key)
   local node = nodes[handle]
   local child = node and findChild(node, key)
   return child and child.value
end
local function at(handle, index)
   local node = nodes[handle]
   return node and node.children[index + 1]
end
local function text(value)
   if value == nil then
      return ""
   end
   return tostr(value)
end
local function whole(value)
   local number = tonumber(value)
   return number and trunc(number) or 0
end
local function real(value)
   return f32(tonumber(value) or 0)
end
local function flag(value)
   return value == true
      or (type(value) == "string" and string.lower(value) == "true")
      or value == "1"
end

impl("ParserCreate", "int", function(name)
   local node = mk(name or "", nil)
   if name and name ~= "" then
      named[string.lower(name)] = node.handle
   end
   return node.handle
end)
impl("ParserSelectByKey", "int", function(name)
   local handle = named[string.lower(name)]
   if handle and nodes[handle] then
      current = handle
      return handle
   end
   return 0
end)
impl("ParserClearByHandle", nil, function(handle)
   local node = nodes[handle]
   if not node then
      return
   end
   for _, child in ipairs(node.children) do
      freeTree(child)
   end
   node.children = {}
   node.byKey = nil
   node.value = nil
end)
impl("ParserFreeByHandle", nil, function(handle)
   local node = nodes[handle]
   if not node then
      return
   end
   local parent = node.parent
   if parent then
      table.remove(parent.children, table.find(parent.children, node))
      parent.byKey = nil
   end
   for name, other in pairs(named) do
      if other == handle then
         named[name] = nil
      end
   end
   freeTree(node)
end)
impl("ParserAddChildByIndex", "int", function(handle, key)
   local node = nodes[handle]
   -- The original answers 0 for a handle it does not have.
   if not node then
      return 0
   end
   return add(node, key).handle
end)
-- A float is kept as the number its 15-digit text denotes, which is what a
-- reader of the original's section files gets.
impl("ParserSetValueByKeyByHandle", nil, function(handle, key, value)
   set(handle, key, tostr(value))
end)
impl("ParserSetIntValueByKeyByHandle", nil, function(handle, key, value)
   set(handle, key, RT.toint(value))
end)
impl("ParserSetFloatValueByKeyByHandle", nil, function(handle, key, value)
   set(handle, key, tonumber(fmtfloat(f32(value))))
end)
impl("ParserSetBoolValueByKeyByHandle", nil, function(handle, key, value)
   set(handle, key, value and true or false)
end)
impl("ParserGetValueByKeyByHandle", "str", function(handle, key)
   return text(valueOf(handle, key))
end)
impl("ParserGetIntValueByKeyByHandle", "int", function(handle, key)
   return whole(valueOf(handle, key))
end)
impl("ParserGetFloatValueByKeyByHandle", "float", function(handle, key)
   return real(valueOf(handle, key))
end)
impl("ParserGetBoolValueByKeyByHandle", "bool", function(handle, key)
   return flag(valueOf(handle, key))
end)
impl("ParserGetCountByHandle", "int", function(handle)
   local node = nodes[handle]
   return node and #node.children or 0
end)
impl("ParserSelectByHandleByIndex", "int", function(handle, index)
   local child = at(handle, index)
   return child and child.handle or 0
end)
impl("ParserSelectByHandleByKey", "int", function(handle, key)
   local node = nodes[handle]
   local child = node and findChild(node, key)
   return child and child.handle or 0
end)
impl("ParserGetKeyIndex", "str", function(handle, index)
   local child = at(handle, index)
   return child and child.key or ""
end)
impl("ParserGetKeyByHandle", "str", function(handle)
   local node = nodes[handle]
   return node and node.key or ""
end)
impl("ParserGetValueByHandle", "str", function(handle)
   local node = nodes[handle]
   return text(node and node.value)
end)
impl("ParserGetIntValueByHandle", "int", function(handle)
   local node = nodes[handle]
   return whole(node and node.value)
end)
impl("ParserGetFloatValueByHandle", "float", function(handle)
   local node = nodes[handle]
   return real(node and node.value)
end)
impl("ParserGetBoolValueByHandle", "bool", function(handle)
   local node = nodes[handle]
   return flag(node and node.value)
end)
impl("ParserGetValueByIndexByHandle", "str", function(handle, index)
   local child = at(handle, index)
   return text(child and child.value)
end)
impl("ParserGetIntValueByIndexByHandle", "int", function(handle, index)
   local child = at(handle, index)
   return whole(child and child.value)
end)
impl("ParserGetFloatValueByIndexByHandle", "float", function(handle, index)
   local child = at(handle, index)
   return real(child and child.value)
end)
impl("ParserSelectByHandle", nil, function(handle)
   current = handle
end)
impl("ParserCopyFromByHandle", nil, function(source)
   local into, from = nodes[current], nodes[source]
   if not into or not from then
      return
   end
   for _, child in ipairs(into.children) do
      freeTree(child)
   end
   into.children = {}
   into.byKey = nil
   into.value = from.value
   attach(into, from)
end)

-- The original's section text: "a[*].b = v" and "a.b : struct.begin" paths
-- become nested nodes, an index a node keyed by what the brackets hold.
local function parseSections(source)
   local root = { children = {} }
   local stack = { root }
   local function path(parent, keys)
      local node = parent
      for part in string.gmatch(keys, "[^%.]+") do
         local name, rest = string.match(part, "^([^%[]*)(.*)$")
         local segments = {}
         if name ~= "" then
            segments[1] = name
         end
         for index in string.gmatch(rest, "%[([^%]]*)%]") do
            segments[#segments + 1] = index
         end
         for _, segment in ipairs(segments) do
            local child = { key = segment, children = {} }
            node.children[#node.children + 1] = child
            node = child
         end
      end
      return node
   end
   for raw in string.gmatch(source, "[^\n]*") do
      local code = raw
      local comment = string.find(code, "//", 1, true)
      if comment then
         code = string.sub(code, 1, comment - 1)
      end
      code = string.match(code, "^%s*(.-)%s*$")
      if code == "" then
      elseif code == "section.begin" or string.match(code, "^[%w_]+%s*:%s*section%.begin$") then
         local section = { key = "*", children = {} }
         root.children[#root.children + 1] = section
         stack = { root, section }
      elseif code == "section.end" then
         stack = { root }
      elseif code == "struct.end" then
         if #stack > 1 then
            table.remove(stack)
         end
      else
         local keys = string.match(code, "^(.-)%s*:%s*struct%.begin$")
         if keys then
            stack[#stack + 1] = path(stack[#stack], keys)
         else
            local key, value = string.match(code, "^(.-)%s*=%s?(.*)$")
            if key then
               path(stack[#stack], key).value = value
            end
         end
      end
   end
   return root
end

-- A file with one section loads its contents; several load as children.
impl("ParserLoadFromFileByHandle", nil, function(handle, path)
   local node = nodes[handle]
   if not node then
      return
   end
   local source = C3.read(path)
   if not source then
      return
   end
   local sections = parseSections(source).children
   if #sections == 1 then
      attach(node, sections[1])
   else
      attach(node, { children = sections })
   end
end)

-- The HUD's materials by name, for the interface routines the data calls
-- (the icon a research or an object shows): a material the HUD defines
-- has a width, any other none.
local hudMaterials
impl("GetGUITextureWidth", "int", function(name)
   if not hudMaterials then
      hudMaterials = {}
      -- Each section names its material on a Material.Name line; the
      -- sections open with a header reference, so they are read line by line.
      local source = C3.read "data/hud/hud.mat" or ""
      for line in string.gmatch(source, "[^\n]+") do
         local key, value = string.match(line, "^%s*([%w_%.]+)%s*=%s*(.-)%s*$")
         if key and string.lower(key) == "material.name" and value ~= "" then
            hudMaterials[string.lower(value)] = true
         end
      end
   end
   return if hudMaterials[string.lower(name)] then 1 else 0
end)

-- Minimal game objects for reading the ships and what scenery yields: a
-- handle with a base name, children, a position and collision-inertia
-- values. Creating a unit or scenery object runs its transpiled initial
-- state.
-- No model file is loaded, so an object starts without model-defined
-- children.
local objects, nextObject, myObject = {}, 100000, 0
local stateArguments = {}
local initializers, extractionKind = {}, nil
local liveSceneBoundary = {}

function RT.setInitializers(unitPath, sceneryPath)
   local G = RT.G
   initializers = {
      unit = { path = unitPath, run = G.sm_unit_initial },
      scenery = { path = sceneryPath, run = G.sm_env_initial },
   }
   -- Scenery has set its resource type by the time it registers for gathering.
   local addToResourceGrid = G._res_ResGridAdd
   G._res_ResGridAdd = function(handle)
      if extractionKind == "scenery" and handle == myObject then
         error(liveSceneBoundary, 0)
      end
      return addToResourceGrid(handle)
   end
end

local function runInitial(kind, handle, arguments)
   local initializer = initializers[kind]
   local previous, previousArguments, previousKind = myObject, stateArguments, extractionKind
   myObject, stateArguments, extractionKind = handle, arguments, kind
   local ran, failure = pcall(initializer.run)
   myObject, stateArguments, extractionKind = previous, previousArguments, previousKind
   if not ran and failure ~= liveSceneBoundary then
      error(
         string.format(
            "Initial for %s '%s' (%s): %s",
            kind,
            objects[handle].base,
            initializer.path,
            tostring(failure)
         ),
         0
      )
   end
end

function RT.smarg(name, default)
   local value = stateArguments[name]
   if value == nil then
      return default
   end
   return value
end
local function newObject(base)
   nextObject = nextObject + 1
   objects[nextObject] = {
      base = base,
      children = {},
      named = {},
      behaviours = {},
      x = 0,
      y = 0,
      z = 0,
      ci = {},
      visible = true,
   }
   return nextObject
end
-- Runs fn as the state machine of a new object of a base name, as the
-- engine runs a state on the object it belongs to; returns the object.
function RT.asObject(base, fn)
   local handle = newObject(base)
   local previous = myObject
   myObject = handle
   local ran, failure = pcall(fn)
   myObject = previous
   if not ran then
      error(failure, 0)
   end
   return objects[handle]
end

-- How an object moves along its track points, as its state sets it up:
-- what scenery's own state machines start with.
local function track()
   local object = objects[myObject]
   if not object then
      return nil
   end
   object.track = object.track
      or { points = {}, target = { 0, 0, 0 }, offset_y = 0, move_step = 0, direction = { 0, 0, 0 } }
   return object.track
end
impl("GameObjectMyTrackPointClear", nil, function()
   local t = track()
   if t then
      t.points = {}
   end
end)
impl("GameObjectMyTrackPointAdd", nil, function(x, y, z)
   local t = track()
   if t then
      t.points[#t.points + 1] = { x, y, z }
   end
end)
impl("SetGameObjectMyTrackPointMovementMode", nil, function(mode)
   local t = track()
   if t then
      t.mode = mode
   end
end)
impl("SetGameObjectMyTrackPointMoveStep", nil, function(step)
   local t = track()
   if t then
      t.move_step = step
   end
end)
-- The unit has set up its inertia and wheels by the time it needs the
-- map's pathfinding topology.
for _, name in ipairs { "TopologyGetPathQuadTree", "TopologyGetTopologyQuadTree" } do
   impl(name, "int", function()
      if extractionKind == "unit" then
         error(liveSceneBoundary, 0)
      end
      error(unsupportedBuiltin(name), 2)
   end)
end
impl("SetGameObjectMyTrackPointAnimationNames", nil, function(moving, slow)
   local t = track()
   if t then
      t.animation, t.slow_animation = moving, slow
   end
end)
impl("SetGameObjectMyOffsetY", nil, function(y)
   local t = track()
   if t then
      t.offset_y = y
   end
end)
impl("SetGameObjectMyVirtualDirection", nil, function(x, y, z)
   local t = track()
   if t then
      t.direction = { x, y, z }
   end
end)
impl("SetGameObjectMyStateTargetPosition", nil, function(x, y, z)
   local t = track()
   if t then
      t.target = { x, y, z }
   end
end)
impl("GetGameObjectMyStateTargetPositionX", "float", function()
   local t = track()
   return t and t.target[1] or 0
end)
impl("GetGameObjectMyStateTargetPositionY", "float", function()
   local t = track()
   return t and t.target[2] or 0
end)
impl("GetGameObjectMyStateTargetPositionZ", "float", function()
   local t = track()
   return t and t.target[3] or 0
end)
impl("SwitchTo", nil, function(state)
   local object = objects[myObject]
   if object then
      object.next_state = state
   end
end)
impl("GetPlayerHandleByIndex", "int", function(index)
   return 1 + index
end)
impl("CreatePlayerGameObjectHandleByHandle", "int", function(player, race, sid, x, y, z)
   local handle = newObject(sid)
   local object = objects[handle]
   object.x, object.y, object.z = x or 0, y or 0, z or 0
   local G, T = RT.G, RT.T
   if string.lower(race or "") == G.gc_racename_env then
      -- arg_res as the engine fills it for a scenery object.
      local res = new(T.TRes)
      object.args = { [0] = res, new(T.TIntegerList), new(T.TIntegerList), new(T.TIntegerList) }
      runInitial("scenery", handle, {
         arg_res = res,
         arg_stolist = object.args[1],
         arg_attlist = object.args[2],
         arg_ordlist = object.args[3],
      })
      return handle
   end
   -- arg_obj as the engine fills it for a unit of country
   -- gint_unit_parentcid. Pointers are table references, so the state's
   -- arg_obj and the pointer the original's object lookup returns are the
   -- same record.
   local unit = new(T.TObj)
   local country = G.gint_unit_parentcid
   unit.baseid = G.gc_baseid_obj
   unit.pl = player - 1
   unit.cid = country
   for member = 0, 1023 do
      if G.gCountry[country].members[member] == sid then
         unit.id = member
         break
      end
   end
   object.args = {
      [0] = unit,
      new(T.TIntegerList),
      new(T.TIntegerList),
      new(T.TIntegerList),
      new(T.TIntegerList),
   }
   runInitial("unit", handle, {
      arg_obj = unit,
      arg_stolist = object.args[1],
      arg_attlist = object.args[2],
      arg_ordlist = object.args[3],
      arg_inside = object.args[4],
   })
   return handle
end)
impl("GetGameObjectStateMachineHandle", "int", function(handle)
   return objects[handle] and handle or 0
end)
impl("StateMachineGetArgDataByInd", "ptr", function(handle, index)
   local object = objects[handle]
   return object and object.args and object.args[index] or 0
end)
impl("GetGameObjectMyHandle", "int", function()
   return myObject
end)
impl("GetGameObjectMyBaseName", "str", function()
   return objects[myObject] and objects[myObject].base or ""
end)
impl("GetGameObjectBaseNameByHandle", "str", function(handle)
   return objects[handle] and objects[handle].base or ""
end)
impl("GetGameObjectVisibleByHandle", "bool", function(handle)
   local object = objects[handle]
   return object ~= nil and object.visible
end)
impl("SetGameObjectVisibleByHandle", nil, function(handle, visible)
   local object = objects[handle]
   if object then
      object.visible = visible
   end
end)
impl("GameObjectAddNewChild", "int", function(handle, _, name)
   local child = newObject(name)
   if objects[handle] then
      table.insert(objects[handle].children, child)
   end
   return child
end)
-- A child the state asks for by its name is one of the model's, which is
-- not loaded: it is made when first asked for, apart from the children
-- the scripts add, and keeps what the state sets on it.
impl("GetGameObjectGOHandleChildByCustomName", "int", function(handle, name)
   local object = objects[handle]
   if not object then
      return 0
   end
   local key = string.lower(name)
   if not object.named[key] then
      object.named[key] = newObject(name)
   end
   return object.named[key]
end)
-- A behaviour on an object, with the properties the state sets on it.
local behaviours, nextBehaviour = {}, 0
impl("BehaviourCreate", "int", function(handle, kind)
   local object = objects[handle]
   if not object then
      return 0
   end
   nextBehaviour = nextBehaviour + 1
   local behaviour = { kind = kind, floats = {}, vectors = {} }
   behaviours[nextBehaviour] = behaviour
   table.insert(object.behaviours, behaviour)
   return nextBehaviour
end)
impl("SetBehaviourFloatProperty", nil, function(handle, name, value)
   local behaviour = behaviours[handle]
   if behaviour then
      behaviour.floats[string.lower(name)] = value
   end
end)
impl("SetBehaviourAffineVectorProperty", nil, function(handle, name, x, y, z)
   local behaviour = behaviours[handle]
   if behaviour then
      behaviour.vectors[string.lower(name)] = { x, y, z }
   end
end)
-- The children an object's state asked for by name, each with its
-- position and behaviours.
function RT.namedChildren(handle)
   local object = objects[handle]
   local list = {}
   if not object then
      return list
   end
   for _, child in pairs(object.named) do
      local found = objects[child]
      list[#list + 1] =
         { name = found.base, x = found.x, y = found.y, z = found.z, behaviours = found.behaviours }
   end
   table.sort(list, function(a, b)
      return a.name < b.name
   end)
   return list
end
impl("GetGameObjectCountChildByHandle", "int", function(handle)
   return objects[handle] and #objects[handle].children or 0
end)
impl("GetGameObjectGOHandleChildByHandle", "int", function(handle, index)
   return objects[handle] and objects[handle].children[index + 1] or 0
end)
local function place(handle, x, y, z)
   local object = objects[handle]
   if object then
      object.x, object.y, object.z = x, y, z
   end
end
impl("SetGameObjectMatrixByHandle", nil, place)
impl("SetGameObjectPositionByHandle", nil, place)
impl("GetGameObjectPositionXByHandle", "float", function(handle)
   return objects[handle] and f32(objects[handle].x) or 0
end)
impl("GetGameObjectPositionYByHandle", "float", function(handle)
   return objects[handle] and f32(objects[handle].y) or 0
end)
impl("GetGameObjectPositionZByHandle", "float", function(handle)
   return objects[handle] and f32(objects[handle].z) or 0
end)
impl("SetGameObjectCIIntersectRadiusByHandle", nil, function(handle, value)
   if objects[handle] then
      objects[handle].ci.radius = value
   end
end)
impl("SetGameObjectCIMassByHandle", nil, function(handle, value)
   if objects[handle] then
      objects[handle].ci.mass = value
   end
end)
impl("GetGameObjectCIIntersectRadiusByHandle", "float", function(handle)
   return objects[handle] and objects[handle].ci.radius or 0
end)
impl("GetGameObjectCIMassByHandle", "float", function(handle)
   return objects[handle] and objects[handle].ci.mass or 0
end)

return RT
