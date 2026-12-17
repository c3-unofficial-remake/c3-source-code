--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Parses and transpiles original mission state-machine files (.aix) into Luau
-- using @original/sections, @original/parse, and @original/emit, and runs them
-- against the authoritative server API (@engine/server, @engine/server/entities,
-- @lib/expr).
local sections = require "@original/sections"
local parse = require "@original/parse"
local emit = require "@original/emit"
local RT = require "@original/runtime"
local server = require "@engine/server"
local entities = require "@engine/server/entities"
local E = require "@lib/expr"

local SE = entities.entity

export type ScriptStateSource = {
   name: string,
   code: string,
}

export type CountryEntry = {
   index: number,
   nation_id: string,
}

export type MemberEntry = {
   nation_id: string,
   member_index: number,
   object_sid: string,
}

export type UpgradeEntry = {
   nation_id: string,
   slot: number,
   upgrade_id: string,
}

export type MissionTables = {
   countries: { CountryEntry },
   members: { MemberEntry },
   upgrades: { UpgradeEntry },
}

type NumAst = { k: "num", v: number }
type NamedTypeAst = { k: "named", name: string, l: string }
type ArrayTypeAst = { k: "array", lo: NumAst, hi: NumAst, el: TypeAst }
type TypeAst = NamedTypeAst | ArrayTypeAst

type FieldDecl = { name: string, l: string, tast: TypeAst }
type MethodParam = { name: string, l: string, mode: string, tast: TypeAst }
type MethodSig = {
   name: string,
   l: string,
   params: { MethodParam },
   retast: TypeAst?,
   isfunc: boolean,
   scope: { vars: { [string]: unknown } },
}
type BuiltinSig = { name: string, ret: string? }
type ScalarType = { k: string }
type ConstDecl = { v: number, t: ScalarType, name: string }
type GlobalDecl = { tast: TypeAst, name: string }
type RecordType = { methods: { [string]: MethodSig } }
type ParsedUnit = {
   name: string,
   src: string,
   state: string,
   lines: number,
   items: { unknown },
}
type EmitCompiler = {
   consts: { [string]: ConstDecl },
   globals: { [string]: GlobalDecl },
   types: { [string]: RecordType },
   declareRegister: (self: EmitCompiler, name: string, fields: { FieldDecl }) -> (),
   declareUnit: (self: EmitCompiler, unit: ParsedUnit) -> (),
   declareUnit2: (self: EmitCompiler, unit: ParsedUnit) -> (),
   emitStateMachine: (self: EmitCompiler, unit: ParsedUnit, fnName: string) -> string,
}

type IntList = {
   _count: () -> number,
   _get: (index: number) -> number,
}
type WeaponSlot = { damage: number }
type FieldProxy = typeof(setmetatable({}, {
   __index = function(_: unknown, _key: string): unknown
      return nil
   end,
   __newindex = function(_: unknown, _key: string, _val: unknown) end,
}))
type ScenarioGroup = { unitslist: IntList }
type Globals = { [string]: unknown }
type Builtins = { [string]: (...unknown) -> ...unknown }
type TypesTable = {
   TIntegerList: {
      m: {
         GetCount: (list: IntList) -> number,
         Get: (list: IntList, idx: number) -> number,
      },
   },
}
export type StateChunk = (Globals, Builtins, TypesTable, { [string]: unknown }, typeof(RT)) -> ()

local MAX_PLAYERS = 16
local BASE_OBJECT_ID = 1
local MAX_GROUPS = 64

local function namedType(name: string): NamedTypeAst
   return { k = "named", name = name, l = string.lower(name) }
end

local function arrayType(size: number, element: TypeAst): ArrayTypeAst
   return {
      k = "array",
      lo = { k = "num", v = 0 },
      hi = { k = "num", v = size - 1 },
      el = element,
   }
end

local function field(name: string, tast: TypeAst): FieldDecl
   return { name = name, l = string.lower(name), tast = tast }
end

local function methodSig(name: string, params: { MethodParam }, ret: TypeAst?): MethodSig
   return {
      name = name,
      l = string.lower(name),
      params = params,
      retast = ret,
      isfunc = ret ~= nil,
      scope = { vars = {} },
   }
end

local MISSION_SIGS: { [string]: BuiltinSig } = {
   log = { name = "Log" },
   _misc_setcampaignach = { name = "_misc_SetCampaignAch" },
   _country_getidbysid = { name = "_country_GetIDBySID", ret = "int" },
   _unit_convertobjsidtoid = { name = "_unit_ConvertObjSIDToID", ret = "int" },
   _country_getupgradeindexbyupgradeid = {
      name = "_country_GetUpgradeIndexByUpgradeID",
      ret = "int",
   },
   getcountofplayers = { name = "GetCountOfPlayers", ret = "int" },
   getplayerhandlebyindex = { name = "GetPlayerHandleByIndex", ret = "int" },
   getplayergameobjectscountbyhandle = { name = "GetPlayerGameObjectsCountByHandle", ret = "int" },
   getgameobjecthandlebyindex = { name = "GetGameObjectHandleByIndex", ret = "int" },
   _misc_getbaseobjid = { name = "_misc_GetBaseObjID", ret = "int" },
   _unit_gettobj = { name = "_unit_GetTObj", ret = "ptr" },
   _unit_isbuilding = { name = "_unit_IsBuilding", ret = "bool" },
   _unit_changeplayer = { name = "_unit_ChangePlayer" },
   _misc_stringtointlist = { name = "_misc_StringToIntList", ret = "bool" },
   strtoint = { name = "StrToInt", ret = "int" },
   inttostr = { name = "IntToStr", ret = "str" },
}

local function makeCompiler(): EmitCompiler
   local comp: EmitCompiler = emit.new(MISSION_SIGS)
   local INT: ScalarType = { k = "int" }

   comp.consts["gc_maxplayercount"] = { v = MAX_PLAYERS, t = INT, name = "gc_MaxPlayerCount" }
   comp.consts["gc_baseid_obj"] = { v = BASE_OBJECT_ID, t = INT, name = "gc_baseid_obj" }
   comp.consts["gc_scenario_maxgroups"] =
      { v = MAX_GROUPS, t = INT, name = "gc_scenario_maxgroups" }

   local intT = namedType "Integer"
   local boolT = namedType "Boolean"
   local strT = namedType "String"

   comp:declareRegister("TObj", {
      field("cid", intT),
      field("id", intT),
      field("bbuilt", boolT),
      field("hp", intT),
   })
   comp:declareRegister("TObjProp", {
      field("sid", strT),
   })
   comp:declareRegister("TWeapon", {
      field("damage", intT),
   })
   comp:declareRegister("TObjBase", {
      field("maxhp", intT),
      field("buildtime", intT),
      field("shield", intT),
      field("weapon", arrayType(4, namedType "TWeapon")),
   })
   comp:declareRegister("TUpgradeState", {
      field("done", boolT),
   })
   comp:declareRegister("TPlayerCounter", {
      field("built", arrayType(32, arrayType(256, intT))),
   })
   comp:declareRegister("TIntegerList", {})
   local intListRec = comp.types["tintegerlist"]
   intListRec.methods["getcount"] = methodSig("GetCount", {}, intT)
   intListRec.methods["get"] =
      methodSig("Get", { { name = "index", l = "index", mode = "", tast = intT } }, intT)

   comp:declareRegister("TPlayer", {
      field("farm", intT),
      field("squads", namedType "TIntegerList"),
      field("objbase", arrayType(32, arrayType(256, namedType "TObjBase"))),
      field("upgstate", arrayType(32, arrayType(512, namedType "TUpgradeState"))),
      field("counter", namedType "TPlayerCounter"),
   })
   comp:declareRegister("TScenarioGroup", {
      field("unitslist", namedType "TIntegerList"),
   })
   comp:declareRegister("TScenario", {
      field("groups", arrayType(MAX_GROUPS, namedType "TScenarioGroup")),
   })
   comp:declareRegister("TInterfaceStates", {
      field("bstandground", boolT),
      field("bnostandground", boolT),
   })
   comp:declareRegister("TInterface", {
      field("states", namedType "TInterfaceStates"),
   })

   comp.globals["stringregister0"] = { tast = strT, name = "StringRegister0" }
   comp.globals["intregister0"] = { tast = intT, name = "IntRegister0" }
   comp.globals["gplayer"] =
      { tast = arrayType(MAX_PLAYERS, namedType "TPlayer"), name = "gPlayer" }
   comp.globals["gobjprop"] =
      { tast = arrayType(32, arrayType(256, namedType "TObjProp")), name = "gObjProp" }
   comp.globals["gscenario"] = { tast = namedType "TScenario", name = "gScenario" }
   comp.globals["ginterface"] = { tast = namedType "TInterface", name = "gInterface" }
   comp.globals["gintegerlist"] = { tast = namedType "TIntegerList", name = "gIntegerList" }

   return comp
end

local M = {}

-- Extracts named states and their code lines from an .aix section file using
-- @original/sections.
local function parseStates(sourceName: string, aixSource: string): { ScriptStateSource }
   if aixSource == "" then
      return {}
   end
   local label = if sourceName ~= "" then sourceName else "mission.aix"
   local doc = sections.parse(label, aixSource)
   local reader = sections.reader(function(_path: string)
      return doc
   end)
   local states: { ScriptStateSource } = {}
   for _, entry in ipairs(reader.all(label)) do
      local root = entry.root
      if root.k == "o" then
         local nameNode = root.f.name
         local codeNode = root.f.code
         if
            nameNode ~= nil
            and nameNode.k == "s"
            and nameNode.s ~= ""
            and codeNode ~= nil
            and codeNode.k == "a"
         then
            local lines: { string } = {}
            for _, item in ipairs(codeNode.i) do
               if item.k == "s" then
                  local line = item.s
                  if string.sub(line, 1, 1) == ";" then
                     line = string.sub(line, 2)
                  end
                  lines[#lines + 1] = line
               end
            end
            if #lines > 0 then
               states[#states + 1] = { name = nameNode.s, code = table.concat(lines, "\n") }
            end
         end
      end
   end
   return states
end

-- Parses an .aix section file and transpiles each named state into Luau source.
function M.transpile(sourceName: string, aixSource: string): { [string]: string }
   local states = parseStates(sourceName, aixSource)
   local comp = makeCompiler()
   local emitted: { [string]: string } = {}
   for _, entry in ipairs(states) do
      if entry.name ~= "" and entry.code ~= "" then
         local fnName = "state_" .. string.gsub(entry.name, "[^%w_]", "_")
         local items, errors = parse.parse(entry.code, entry.name, { args = true })
         if errors[1] then
            error(entry.name .. ": " .. tostring(errors[1].msg), 0)
         end
         local lineCount = select(2, string.gsub(entry.code, "\n", "")) + 1
         local unit: ParsedUnit = {
            name = entry.name,
            src = entry.code,
            state = fnName,
            lines = lineCount,
            items = items,
         }
         comp:declareUnit(unit)
         comp:declareUnit2(unit)
         emitted[entry.name] = comp:emitStateMachine(unit, fnName)
      end
   end
   return emitted
end

-- Binds compiled state chunks to a mission runtime environment backed by
-- @engine/server, @engine/server/entities, and @lib/expr.
function M.create(chunks: { [string]: StateChunk }, tables: MissionTables)
   local nationByCid: { [number]: string } = {}
   local cidByNation: { [string]: number } = {}
   for _, entry in ipairs(tables.countries) do
      local lower = string.lower(entry.nation_id)
      nationByCid[entry.index] = lower
      cidByNation[lower] = entry.index
   end

   local sidByCidId: { [number]: { [number]: string } } = {}
   local idByCidSid: { [number]: { [string]: number } } = {}
   for _, entry in ipairs(tables.members) do
      local cid = cidByNation[string.lower(entry.nation_id)]
      if cid ~= nil then
         local byId = sidByCidId[cid]
         if byId == nil then
            byId = {}
            sidByCidId[cid] = byId
         end
         byId[entry.member_index] = string.lower(entry.object_sid)

         local bySid = idByCidSid[cid]
         if bySid == nil then
            bySid = {}
            idByCidSid[cid] = bySid
         end
         bySid[string.lower(entry.object_sid)] = entry.member_index
      end
   end

   local upgradeByCidSlot: { [number]: { [number]: string } } = {}
   local slotByCidUpgrade: { [number]: { [string]: number } } = {}
   for _, entry in ipairs(tables.upgrades) do
      local cid = cidByNation[string.lower(entry.nation_id)]
      if cid ~= nil then
         local bySlot = upgradeByCidSlot[cid]
         if bySlot == nil then
            bySlot = {}
            upgradeByCidSlot[cid] = bySlot
         end
         bySlot[entry.slot] = entry.upgrade_id

         local byId = slotByCidUpgrade[cid]
         if byId == nil then
            byId = {}
            slotByCidUpgrade[cid] = byId
         end
         byId[string.lower(entry.upgrade_id)] = entry.slot
      end
   end

   -- The match slot of a mission player, as the mission's progression binds it.
   local slotOf: (number) -> number? = function(_player: number): number?
      return nil
   end

   local defCache: { [number]: { cid: number, id: number, nation: string, sid: string } } = {}
   local function resolveDef(
      defIndex: number
   ): { cid: number, id: number, nation: string, sid: string }?
      local cached = defCache[defIndex]
      if cached ~= nil then
         return cached
      end
      local full = server.catalog.name(defIndex)
      if full == nil then
         return nil
      end
      local nation, sid = string.match(full, "^([^/]+)/(.+)$")
      if nation == nil or sid == nil then
         return nil
      end
      local lowerNation = string.lower(nation)
      local lowerSid = string.lower(sid)
      local cid = cidByNation[lowerNation] or -1
      local bySid = idByCidSid[cid]
      local id = if bySid ~= nil then (bySid[lowerSid] or -1) else -1
      local info = { cid = cid, id = id, nation = lowerNation, sid = lowerSid }
      defCache[defIndex] = info
      return info
   end

   local function playerEntitiesPlan(slot: number): { number }
      return entities.all():filter(E.eq(SE.slot, slot)):ids()
   end

   local function playerSquadCount(slot: number): number
      local grouped = entities
         .all()
         :filter(E.and_(E.eq(SE.slot, slot), E.ne(SE.squad, 0)))
         :group(SE.squad)
         :counts()
      return #grouped
   end

   local function standGroundCounts(slot: number): (number, number)
      local eligible =
         E.and_(E.eq(SE.slot, slot), E.has(SE.CombatPolicy), E.not_(E.has(SE.ConstructionSite)))
      local total = entities.all():filter(eligible):count()
      if total == 0 then
         return 0, 0
      end
      local holding = entities
         .all()
         :filter(
            E.and_(
               eligible,
               E.has_flag(SE.CombatPolicy.flags, server.enums.CombatPolicyFlags.HoldGround)
            )
         )
         :count()
      return total, holding
   end

   -- Cached per-player entity snapshot refreshed on each count query.
   local handleSnapshots: { [number]: { number } } = {}
   local playerObjsMeta: { [number]: { [number]: { [number]: FieldProxy } } } = {}
   local playerBuiltCounts: { [number]: { [number]: { [number]: number } } } = {}
   type ObjectMemory = {
      [string]: { values: { [string]: unknown }, weapons: { [string]: WeaponSlot } },
   }
   local objectMemory: ObjectMemory = {}

   local function makeObjBase(playerIndex: number, cid: number, id: number): FieldProxy
      local memoryKey = tostring(playerIndex) .. "," .. tostring(cid) .. "," .. tostring(id)
      local memory = objectMemory[memoryKey]
      if memory == nil then
         memory = { values = { maxhp = 0, buildtime = 0, shield = 0 }, weapons = {} }
         objectMemory[memoryKey] = memory
      end
      local values, weapons = memory.values, memory.weapons
      local weapon = setmetatable({}, {
         __index = function(_: unknown, wIdx: number): WeaponSlot
            local w = weapons[tostring(wIdx)]
            if w == nil then
               w = { damage = 0 }
               weapons[tostring(wIdx)] = w
            end
            return w
         end,
      })
      return setmetatable({}, {
         __index = function(_: unknown, key: string): unknown
            return if key == "weapon" then weapon else values[key]
         end,
         __newindex = function(_: unknown, key: string, val: unknown)
            values[key] = val
            if key == "shield" and type(val) == "number" and val > 0 then
               local slot = slotOf(playerIndex)
               local nation = nationByCid[cid]
               local byId = sidByCidId[cid]
               local sid = if byId ~= nil then byId[id] else nil
               if slot ~= nil and nation ~= nil and sid ~= nil then
                  server.economy.add_health_modifier(slot, nation .. "/" .. sid, 0, val)
               end
            end
         end,
      })
   end

   local function makePlayer(playerIndex: number): FieldProxy
      local squadList: IntList = {
         _count = function(): number
            local slot = slotOf(playerIndex)
            if slot == nil then
               return 0
            end
            return playerSquadCount(slot)
         end,
         _get = function(_index: number): number
            return 0
         end,
      }

      local objbase = setmetatable({}, {
         __index = function(_, cid: number)
            local byPlayer = playerObjsMeta[playerIndex]
            if byPlayer == nil then
               byPlayer = {}
               playerObjsMeta[playerIndex] = byPlayer
            end
            local byCid = byPlayer[cid]
            if byCid == nil then
               byCid = {}
               byPlayer[cid] = byCid
            end
            return setmetatable({}, {
               __index = function(_: unknown, id: number): FieldProxy
                  local entry = byCid[id]
                  if not entry then
                     entry = makeObjBase(playerIndex, cid, id)
                     byCid[id] = entry
                  end
                  return entry
               end,
            })
         end,
      })

      local upgstate = setmetatable({}, {
         __index = function(_, cid: number)
            return setmetatable({}, {
               __index = function(_, upgSlot: number)
                  return setmetatable({}, {
                     __index = function(_, key: string): unknown
                        if key == "done" then
                           local slot = slotOf(playerIndex)
                           local nation = nationByCid[cid]
                           local bySlot = upgradeByCidSlot[cid]
                           local upgId = if bySlot ~= nil then bySlot[upgSlot] else nil
                           if slot == nil or nation == nil or upgId == nil then
                              return false
                           end
                           return server.economy.researched(slot, nation .. "/" .. upgId)
                        end
                        return nil
                     end,
                  })
               end,
            })
         end,
      })

      local counter = {
         built = setmetatable({}, {
            __index = function(_, cid: number)
               local byPlayer = playerBuiltCounts[playerIndex]
               if byPlayer == nil then
                  byPlayer = {}
                  playerBuiltCounts[playerIndex] = byPlayer
               end
               local byCid = byPlayer[cid]
               if byCid == nil then
                  byCid = {}
                  byPlayer[cid] = byCid
               end
               return setmetatable({}, {
                  __index = function(_, id: number): number
                     return byCid[id] or 0
                  end,
                  __newindex = function(_, id: number, val: number)
                     byCid[id] = val
                  end,
               })
            end,
         }),
      }

      return setmetatable({}, {
         __index = function(_: unknown, key: string): unknown
            if key == "farm" then
               local slot = slotOf(playerIndex)
               if slot == nil then
                  return 0
               end
               return server.economy.state(slot).population_limit
            elseif key == "squads" then
               return squadList
            elseif key == "objbase" then
               return objbase
            elseif key == "upgstate" then
               return upgstate
            elseif key == "counter" then
               return counter
            end
            return nil
         end,
         __newindex = function(_: unknown, key: string, val: unknown)
            if key == "farm" and type(val) == "number" then
               local slot = slotOf(playerIndex)
               if slot ~= nil then
                  server.economy.set_population_limit(slot, math.max(0, math.floor(val)))
               end
            end
         end,
      })
   end

   local playersCache: { [number]: FieldProxy } = {}
   local gPlayer = setmetatable({}, {
      __index = function(_: unknown, playerIndex: number): FieldProxy
         local p = playersCache[playerIndex]
         if not p then
            p = makePlayer(playerIndex)
            playersCache[playerIndex] = p
         end
         return p
      end,
   })

   local gObjProp = setmetatable({}, {
      __index = function(_, cid: number)
         return setmetatable({}, {
            __index = function(_, id: number): { sid: string }
               local byId = sidByCidId[cid]
               local sid = if byId ~= nil then (byId[id] or "") else ""
               return { sid = sid }
            end,
         })
      end,
   })

   local readGroup: (number) -> { number } = function(_index: number): { number }
      return {}
   end
   local groupListCache: { [number]: ScenarioGroup } = {}
   local gScenario = {
      groups = setmetatable({}, {
         __index = function(_, groupIndex: number): ScenarioGroup
            local g = groupListCache[groupIndex]
            if g == nil then
               local cachedIds: { number } = {}
               g = {
                  unitslist = {
                     _count = function(): number
                        cachedIds = readGroup(groupIndex)
                        return #cachedIds
                     end,
                     _get = function(idx: number): number
                        return cachedIds[idx + 1] or 0
                     end,
                  },
               }
               groupListCache[groupIndex] = g
            end
            return g
         end,
      }),
   }

   local gInterface = {
      states = setmetatable({}, {
         __index = function(_, key: string): boolean
            local slot = slotOf(0)
            if slot == nil then
               return false
            end
            local total, holding = standGroundCounts(slot)
            if key == "bstandground" then
               return holding > 0
            elseif key == "bnostandground" then
               return total > holding
            end
            return false
         end,
      }),
   }

   local intListItems: { number } = {}
   local gIntegerList: IntList = {
      _count = function(): number
         return #intListItems
      end,
      _get = function(idx: number): number
         return intListItems[idx + 1] or 0
      end,
   }

   local T: TypesTable = {
      TIntegerList = {
         m = {
            GetCount = function(list: IntList): number
               return list._count()
            end,
            Get = function(list: IntList, idx: number): number
               return list._get(idx)
            end,
         },
      },
   }

   local function makeObjProxy(entityId: number): FieldProxy | number
      local unit = server.unit(entityId)
      if unit == nil then
         return 0
      end
      local defInfo = resolveDef(unit.definition)
      local cid = if defInfo ~= nil then defInfo.cid else -1
      local id = if defInfo ~= nil then defInfo.id else -1
      return setmetatable({}, {
         __index = function(_: unknown, key: string): unknown
            if key == "cid" then
               return cid
            elseif key == "id" then
               return id
            elseif key == "bbuilt" then
               local site = server.components.ConstructionSite(entityId)
               return site == nil or site.status == server.enums.ConstructionStatus.Complete
            elseif key == "hp" then
               local health = server.components.Health(entityId)
               return if health ~= nil then health.current_hit_points else 0
            end
            return 0
         end,
         __newindex = function(_: unknown, key: string, val: unknown)
            if key == "hp" and type(val) == "number" and val > 0 then
               local health = server.components.Health(entityId)
               if health == nil then
                  return
               end
               local hp = math.floor(val)
               server.editing.health(entityId, hp, math.max(health.maximum_hit_points, hp))
            end
         end,
      })
   end

   local B: Builtins = {
      Log = function(text: unknown)
         print(text)
      end,
      -- A campaign's achievement tag goes to the mission's players.
      _misc_SetCampaignAch = function(ach: unknown)
         if type(ach) == "string" or type(ach) == "number" then
            local mission = require "@engine/mission"
            mission.achievement(tostring(ach))
         end
      end,
      _country_GetIDBySID = function(csid: unknown): number
         return cidByNation[string.lower(if type(csid) == "string" then csid else "")] or -1
      end,
      _unit_ConvertObjSIDToID = function(cid: unknown, sid: unknown): number
         if type(cid) ~= "number" or type(sid) ~= "string" then
            return -1
         end
         local bySid = idByCidSid[cid]
         if bySid == nil then
            return -1
         end
         return bySid[string.lower(sid)] or -1
      end,
      _country_GetUpgradeIndexByUpgradeID = function(
         cid: unknown,
         upgsid: unknown,
         _create: unknown
      ): number
         if type(cid) ~= "number" or type(upgsid) ~= "string" then
            return -1
         end
         local byId = slotByCidUpgrade[cid]
         if byId == nil then
            return -1
         end
         return byId[string.lower(upgsid)] or -1
      end,
      GetCountOfPlayers = function(): number
         return MAX_PLAYERS
      end,
      GetPlayerHandleByIndex = function(playerIndex: unknown): number
         return if type(playerIndex) == "number" then playerIndex + 1 else 0
      end,
      GetPlayerGameObjectsCountByHandle = function(playerHandle: unknown): number
         if type(playerHandle) ~= "number" then
            return 0
         end
         local playerIndex = playerHandle - 1
         local slot = slotOf(playerIndex)
         if slot == nil then
            handleSnapshots[playerHandle] = {}
            return 0
         end
         local ids = playerEntitiesPlan(slot)
         handleSnapshots[playerHandle] = ids
         return #ids
      end,
      GetGameObjectHandleByIndex = function(index: unknown, playerHandle: unknown): number
         if type(index) ~= "number" or type(playerHandle) ~= "number" then
            return 0
         end
         local list = handleSnapshots[playerHandle]
         if list == nil then
            return 0
         end
         return list[index + 1] or 0
      end,
      _misc_GetBaseObjID = function(goHandle: unknown): number
         return if type(goHandle) == "number"
               and goHandle ~= 0
               and server.exists(goHandle)
            then BASE_OBJECT_ID
            else 0
      end,
      _unit_GetTObj = function(goHandle: unknown): FieldProxy | number
         if type(goHandle) ~= "number" or goHandle == 0 then
            return 0
         end
         return makeObjProxy(goHandle)
      end,
      _unit_IsBuilding = function(goHandle: unknown): boolean
         if type(goHandle) ~= "number" or goHandle == 0 then
            return false
         end
         return server.components.ConstructionSite(goHandle) ~= nil
      end,
      _unit_ChangePlayer = function(
         goHandle: unknown,
         newPlayerHandle: unknown,
         _a: unknown,
         _b: unknown,
         _c: unknown
      )
         if type(goHandle) ~= "number" or goHandle == 0 or type(newPlayerHandle) ~= "number" then
            return
         end
         local targetSlot = slotOf(newPlayerHandle - 1)
         -- A unit gone since the script listed it changes hands no more.
         if targetSlot ~= nil and server.unit(goHandle) ~= nil then
            server.economy.transfer(goHandle, targetSlot, false)
         end
      end,
      _misc_StringToIntList = function(text: unknown, _list: unknown): boolean
         table.clear(intListItems)
         if type(text) ~= "string" or text == "" then
            return false
         end
         for token in string.gmatch(text, "-?%d+") do
            local n = tonumber(token)
            if n ~= nil then
               intListItems[#intListItems + 1] = n
            end
         end
         return #intListItems > 0
      end,
      StrToInt = function(text: unknown): number
         return math.floor(
            tonumber(if type(text) == "string" or type(text) == "number" then text else 0) or 0
         )
      end,
      IntToStr = function(value: unknown): string
         return tostring(math.floor(if type(value) == "number" then value else 0))
      end,
   }

   local G: Globals = {
      StringRegister0 = "",
      IntRegister0 = 0,
      gPlayer = gPlayer,
      gObjProp = gObjProp,
      gScenario = gScenario,
      gInterface = gInterface,
      gIntegerList = gIntegerList,
   }

   local stateFns: { [string]: () -> () } = {}
   for name, chunk in pairs(chunks) do
      local fnName = "state_" .. string.gsub(name, "[^%w_]", "_")
      chunk(G, B, T, {}, RT)
      local fn = G[fnName]
      if type(fn) == "function" then
         stateFns[string.lower(name)] = fn :: () -> ()
      end
   end

   local function run(stateName: string, arg: string): number
      local fn = stateFns[string.lower(stateName)]
      if fn == nil then
         return 0
      end
      G.StringRegister0 = arg or ""
      G.IntRegister0 = 0
      fn()
      local result = G.IntRegister0
      return if type(result) == "number" then math.floor(result) else 0
   end
   local reserved = {
      StringRegister0 = true,
      IntRegister0 = true,
      gPlayer = true,
      gObjProp = true,
      gScenario = true,
      gInterface = true,
      gIntegerList = true,
   }
   local function save(): { [string]: unknown }
      local kept: { [string]: unknown } = {}
      for key, value in pairs(G) do
         if not reserved[key] and type(value) ~= "function" then
            kept[key] = value
         end
      end
      local built: { { player: number, country: number, object: number, count: number } } = {}
      for player, countries in pairs(playerBuiltCounts) do
         for country, objects in pairs(countries) do
            for object, count in pairs(objects) do
               built[#built + 1] =
                  { player = player, country = country, object = object, count = count }
            end
         end
      end
      return { globals = kept, objects = objectMemory, built = built }
   end
   local function load(saved: { [string]: unknown })
      local kept = saved.globals :: { [string]: unknown }
      objectMemory = saved.objects :: ObjectMemory
      table.clear(playerObjsMeta)
      table.clear(playersCache)
      table.clear(playerBuiltCounts)
      local built =
         saved.built :: { { player: number, country: number, object: number, count: number } }
      for _, row in ipairs(built) do
         local countries = playerBuiltCounts[row.player]
         if countries == nil then
            countries = {}
            playerBuiltCounts[row.player] = countries
         end
         local objects = countries[row.country]
         if objects == nil then
            objects = {}
            countries[row.country] = objects
         end
         objects[row.object] = row.count
      end
      for key, value in pairs(G) do
         if not reserved[key] and type(value) ~= "function" then
            G[key] = nil
         end
      end
      for key, value in pairs(kept) do
         assert(
            not reserved[key] and type(G[key]) ~= "function",
            "A saved mission variable replaces an engine binding"
         )
         G[key] = value
      end
   end
   return {
      run = run,
      save = save,
      load = load,
      bind = function(groups: (number) -> { number }, slots: (number) -> number?)
         readGroup, slotOf = groups, slots
      end,
   }
end

return M
