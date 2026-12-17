--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Entity plan builder: builds lazy, statically-typed
-- queries over computed entity columns and generated [C3ScriptComponent] ECS
-- fields for @engine/client/entities and @engine/server/entities.
--
-- Expressions (Expr<T>) and component handles are opaque values. All
-- comparisons, arithmetic, boolean logic, and component checks live on the
-- shared host-independent `expr` table so operators are never duplicated per
-- host and never collide with ECS field names.

export type EntityOp = { __enum: "EntityOp" }

export type OpTable = {
   Load: EntityOp,
   Constant: EntityOp,
   Add: EntityOp,
   Subtract: EntityOp,
   Multiply: EntityOp,
   Divide: EntityOp,
   Modulo: EntityOp,
   Negate: EntityOp,
   Less: EntityOp,
   LessEqual: EntityOp,
   Equal: EntityOp,
   Has: EntityOp,
   And: EntityOp,
   Or: EntityOp,
   Not: EntityOp,
   Filter: EntityOp,
   Key: EntityOp,
   Subject: EntityOp,
   LoadField: EntityOp,
   SubjectField: EntityOp,
   HasComponent: EntityOp,
   SubjectHasComponent: EntityOp,
   EnabledComponent: EntityOp,
   SubjectEnabledComponent: EntityOp,
   BufferCount: EntityOp,
   SubjectBufferCount: EntityOp,
}

export type Expr<T> = { __expr: T }
export type Component = { __c3_component: true }
export type EnableableComponent = Component & { __c3_enableable: true }
export type BufferComponent = Component & { __c3_buffer: true }

export type Combinators = {
   eq: <T>(a: Expr<T> | T, b: Expr<T> | T) -> Expr<boolean>,
   ne: <T>(a: Expr<T> | T, b: Expr<T> | T) -> Expr<boolean>,
   lt: (a: Expr<number> | number, b: Expr<number> | number) -> Expr<boolean>,
   le: (a: Expr<number> | number, b: Expr<number> | number) -> Expr<boolean>,
   gt: (a: Expr<number> | number, b: Expr<number> | number) -> Expr<boolean>,
   ge: (a: Expr<number> | number, b: Expr<number> | number) -> Expr<boolean>,
   add: (a: Expr<number> | number, b: Expr<number> | number) -> Expr<number>,
   sub: (a: Expr<number> | number, b: Expr<number> | number) -> Expr<number>,
   mul: (a: Expr<number> | number, b: Expr<number> | number) -> Expr<number>,
   div: (a: Expr<number> | number, b: Expr<number> | number) -> Expr<number>,
   mod: (a: Expr<number> | number, b: Expr<number> | number) -> Expr<number>,
   neg: (a: Expr<number>) -> Expr<number>,
   has_flag: (a: Expr<number> | number, flags: Expr<number> | number) -> Expr<boolean>,
   and_: (a: Expr<boolean>, b: Expr<boolean>, ...Expr<boolean>) -> Expr<boolean>,
   or_: (a: Expr<boolean>, b: Expr<boolean>, ...Expr<boolean>) -> Expr<boolean>,
   not_: (a: Expr<boolean>) -> Expr<boolean>,
   has: (component: Component) -> Expr<boolean>,
   enabled: (component: EnableableComponent) -> Expr<boolean>,
   count: (buffer: BufferComponent) -> Expr<number>,
}

-- What a plan compiled to: the program, the constants a run binds, on
-- the server the slot whose side it sees, the subject's world entity ID
-- where it reads one (entities.subject), and whether it starts from the
-- player's selection.
export type Compiled = {
   program: number,
   constants: { number },
   slot: number?,
   subject: number?,
   selection: boolean?,
}

-- A group a grouping answers: its keys in the plan's order, how many it
-- holds and, for ids, their world entity IDs, lowest first.
export type Group = { keys: { number }, count: number, ids: { number }? }

export type Grouped = {
   counts: (self: Grouped) -> { Group },
   ids: (self: Grouped) -> { Group },
   compiled: (self: Grouped) -> Compiled,
}

export type Plan<Set> = {
   filter: (self: Plan<Set>, condition: Expr<boolean>) -> Plan<Set>,
   group: (self: Plan<Set>, ...Expr<any>) -> Grouped,
   about: (self: Plan<Set>, subject: number) -> Plan<Set>,
   within: (self: Plan<Set>, set: Set) -> Plan<Set>,
   count: (self: Plan<Set>) -> number,
   ids: (self: Plan<Set>) -> { number },
   nearest: (self: Plan<Set>, point: vector) -> number?,
   set: (self: Plan<Set>) -> Set,
   compiled: (self: Plan<Set>) -> Compiled,
}

export type Backend<Set> = {
   ops: OpTable,
   compile: (shape: { shape: string, code: { number } }) -> number,
   count: (plan: Compiled, within: Set?) -> number,
   ids: (plan: Compiled, within: Set?) -> { number },
   nearest: (plan: Compiled, point: vector, within: Set?) -> number?,
   groups: (plan: Compiled, ids: boolean, within: Set?) -> { Group },
   set: (plan: Compiled, within: Set?) -> Set,
}

export type Builder<Set> = {
   column: (col: any, subject: boolean) -> any,
   field: (fieldId: any, subject: boolean) -> any,
   component: (componentId: any, subject: boolean, fields: { [string]: any }) -> any,
   plan: (slot: number?, selection: boolean?) -> Plan<Set>,
}

-- Host-independent AST op tags; translated to the host's C3EntityOp enum
-- numbers once per shape when a plan compiles.
local TAG_LOAD = 1
local TAG_CONSTANT = 2
local TAG_ADD = 3
local TAG_SUBTRACT = 4
local TAG_MULTIPLY = 5
local TAG_DIVIDE = 6
local TAG_MODULO = 7
local TAG_NEGATE = 8
local TAG_LESS = 9
local TAG_LESS_EQUAL = 10
local TAG_EQUAL = 11
local TAG_HAS = 12
local TAG_AND = 13
local TAG_OR = 14
local TAG_NOT = 15
local TAG_SUBJECT = 16
local TAG_LOAD_FIELD = 17
local TAG_SUBJECT_FIELD = 18
local TAG_HAS_COMPONENT = 19
local TAG_SUBJECT_HAS_COMPONENT = 20
local TAG_ENABLED_COMPONENT = 21
local TAG_SUBJECT_ENABLED_COMPONENT = 22
local TAG_BUFFER_COUNT = 23
local TAG_SUBJECT_BUFFER_COUNT = 24

type Node = {
   tag: number,
   arg: number?,
   value: number?,
   a: Node?,
   b: Node?,
}

type ComponentInfo = { id: number, subject: boolean }
type Step = { key: boolean, expr: Node }

local componentMeta: { [any]: ComponentInfo } = {}

local function asNumber(enumValue: any): number
   return enumValue :: number
end

local function node(tag: number, a: Node?, b: Node?): Node
   return { tag = tag, a = a, b = b }
end

local function leaf(tag: number, arg: number): Node
   return { tag = tag, arg = arg }
end

local function constant(value: number): Node
   return { tag = TAG_CONSTANT, value = value }
end

-- Lifts a literal number (including opaque enums, which are numbers at
-- runtime) or boolean into a Constant node; leaves an Expr node as-is.
local function lift(operand: any): Node
   local kind = type(operand)
   if kind == "number" then
      return constant(operand)
   end
   if kind == "boolean" then
      return constant(if operand then 1 else 0)
   end
   return operand :: Node
end

local function componentInfo(comp: any, call: string): ComponentInfo
   local info = componentMeta[comp]
   if not info then
      error(`{call}: expected an entity component handle`, 3)
   end
   return info
end

local expr: Combinators = table.freeze {
   eq = function<T>(a: Expr<T> | T, b: Expr<T> | T): Expr<boolean>
      return node(TAG_EQUAL, lift(a), lift(b)) :: any
   end,
   ne = function<T>(a: Expr<T> | T, b: Expr<T> | T): Expr<boolean>
      return node(TAG_NOT, node(TAG_EQUAL, lift(a), lift(b))) :: any
   end,
   lt = function(a: Expr<number> | number, b: Expr<number> | number): Expr<boolean>
      return node(TAG_LESS, lift(a), lift(b)) :: any
   end,
   le = function(a: Expr<number> | number, b: Expr<number> | number): Expr<boolean>
      return node(TAG_LESS_EQUAL, lift(a), lift(b)) :: any
   end,
   -- a > b is b < a, a >= b is b <= a.
   gt = function(a: Expr<number> | number, b: Expr<number> | number): Expr<boolean>
      return node(TAG_LESS, lift(b), lift(a)) :: any
   end,
   ge = function(a: Expr<number> | number, b: Expr<number> | number): Expr<boolean>
      return node(TAG_LESS_EQUAL, lift(b), lift(a)) :: any
   end,
   add = function(a: Expr<number> | number, b: Expr<number> | number): Expr<number>
      return node(TAG_ADD, lift(a), lift(b)) :: any
   end,
   sub = function(a: Expr<number> | number, b: Expr<number> | number): Expr<number>
      return node(TAG_SUBTRACT, lift(a), lift(b)) :: any
   end,
   mul = function(a: Expr<number> | number, b: Expr<number> | number): Expr<number>
      return node(TAG_MULTIPLY, lift(a), lift(b)) :: any
   end,
   div = function(a: Expr<number> | number, b: Expr<number> | number): Expr<number>
      return node(TAG_DIVIDE, lift(a), lift(b)) :: any
   end,
   mod = function(a: Expr<number> | number, b: Expr<number> | number): Expr<number>
      return node(TAG_MODULO, lift(a), lift(b)) :: any
   end,
   neg = function(a: Expr<number>): Expr<number>
      return node(TAG_NEGATE, lift(a)) :: any
   end,
   has_flag = function(a: Expr<number> | number, flags: Expr<number> | number): Expr<boolean>
      return node(TAG_HAS, lift(a), lift(flags)) :: any
   end,
   and_ = function(a: Expr<boolean>, b: Expr<boolean>, ...: Expr<boolean>): Expr<boolean>
      local result = node(TAG_AND, lift(a), lift(b))
      for index = 1, select("#", ...) do
         local more = select(index, ...)
         result = node(TAG_AND, result, lift(more))
      end
      return result :: any
   end,
   or_ = function(a: Expr<boolean>, b: Expr<boolean>, ...: Expr<boolean>): Expr<boolean>
      local result = node(TAG_OR, lift(a), lift(b))
      for index = 1, select("#", ...) do
         local more = select(index, ...)
         result = node(TAG_OR, result, lift(more))
      end
      return result :: any
   end,
   not_ = function(a: Expr<boolean>): Expr<boolean>
      return node(TAG_NOT, lift(a)) :: any
   end,
   has = function(comp: Component): Expr<boolean>
      local info = componentInfo(comp, "E.has")
      return leaf(
            if info.subject then TAG_SUBJECT_HAS_COMPONENT else TAG_HAS_COMPONENT,
            info.id
         ) :: any
   end,
   enabled = function(comp: EnableableComponent): Expr<boolean>
      local info = componentInfo(comp, "E.enabled")
      return leaf(
         if info.subject then TAG_SUBJECT_ENABLED_COMPONENT else TAG_ENABLED_COMPONENT,
         info.id
      ) :: any
   end,
   count = function(buf: BufferComponent): Expr<number>
      local info = componentInfo(buf, "E.count")
      return leaf(
            if info.subject then TAG_SUBJECT_BUFFER_COUNT else TAG_BUFFER_COUNT,
            info.id
         ) :: any
   end,
}

local function create<Set>(backend: Backend<Set>): Builder<Set>
   local ops = backend.ops
   local opForTag: { [number]: number } = {
      [TAG_LOAD] = asNumber(ops.Load),
      [TAG_CONSTANT] = asNumber(ops.Constant),
      [TAG_ADD] = asNumber(ops.Add),
      [TAG_SUBTRACT] = asNumber(ops.Subtract),
      [TAG_MULTIPLY] = asNumber(ops.Multiply),
      [TAG_DIVIDE] = asNumber(ops.Divide),
      [TAG_MODULO] = asNumber(ops.Modulo),
      [TAG_NEGATE] = asNumber(ops.Negate),
      [TAG_LESS] = asNumber(ops.Less),
      [TAG_LESS_EQUAL] = asNumber(ops.LessEqual),
      [TAG_EQUAL] = asNumber(ops.Equal),
      [TAG_HAS] = asNumber(ops.Has),
      [TAG_AND] = asNumber(ops.And),
      [TAG_OR] = asNumber(ops.Or),
      [TAG_NOT] = asNumber(ops.Not),
      [TAG_SUBJECT] = asNumber(ops.Subject),
      [TAG_LOAD_FIELD] = asNumber(ops.LoadField),
      [TAG_SUBJECT_FIELD] = asNumber(ops.SubjectField),
      [TAG_HAS_COMPONENT] = asNumber(ops.HasComponent),
      [TAG_SUBJECT_HAS_COMPONENT] = asNumber(ops.SubjectHasComponent),
      [TAG_ENABLED_COMPONENT] = asNumber(ops.EnabledComponent),
      [TAG_SUBJECT_ENABLED_COMPONENT] = asNumber(ops.SubjectEnabledComponent),
      [TAG_BUFFER_COUNT] = asNumber(ops.BufferCount),
      [TAG_SUBJECT_BUFFER_COUNT] = asNumber(ops.SubjectBufferCount),
   }
   local OP_CONSTANT = asNumber(ops.Constant)
   local OP_FILTER = asNumber(ops.Filter)
   local OP_KEY = asNumber(ops.Key)

   local shapes: { [string]: number } = {}

   -- Lays the expression out in postfix: its operands, then its operation.
   local function emit(nodeExpr: Node, code: { number }, constants: { number })
      if nodeExpr.arg ~= nil then
         table.insert(code, opForTag[nodeExpr.tag])
         table.insert(code, nodeExpr.arg)
      elseif nodeExpr.tag == TAG_CONSTANT then
         table.insert(constants, assert(nodeExpr.value))
         table.insert(code, OP_CONSTANT)
         table.insert(code, #constants - 1)
      else
         emit(assert(nodeExpr.a), code, constants)
         if nodeExpr.b then
            emit(nodeExpr.b, code, constants)
         end
         table.insert(code, opForTag[nodeExpr.tag])
         table.insert(code, 0)
      end
   end

   local function compile(
      steps: { Step },
      slot: number?,
      subject: number?,
      selection: boolean?
   ): Compiled
      local code, constants = {}, {}
      for _, step in steps do
         emit(step.expr, code, constants)
         table.insert(code, if step.key then OP_KEY else OP_FILTER)
         table.insert(code, 0)
      end
      local shape = table.concat(code, ",")
      local program = shapes[shape]
      if program == nil then
         program = backend.compile { shape = shape, code = code }
         shapes[shape] = program
      end
      return {
         program = program,
         constants = constants,
         slot = slot,
         subject = subject,
         selection = selection,
      }
   end

   type PlanState = {
      steps: { Step },
      slot: number?,
      subject: number?,
      inside: Set?,
      selection: boolean?,
      memo: Compiled?,
   }

   type GroupedState = {
      plan: PlanState,
   }

   local PlanMethods = {}
   PlanMethods.__index = PlanMethods
   local GroupedMethods = {}
   GroupedMethods.__index = GroupedMethods

   local function compiled(state: PlanState): Compiled
      local done = state.memo
      if done then
         return done
      end
      local made = compile(state.steps, state.slot, state.subject, state.selection)
      state.memo = made
      return made
   end

   local function makePlan(
      steps: { Step },
      slot: number?,
      subject: number?,
      inside: Set?,
      selection: boolean?
   ): Plan<Set>
      local state: PlanState = {
         steps = steps,
         slot = slot,
         subject = subject,
         inside = inside,
         selection = selection,
      }
      return (setmetatable(state, PlanMethods) :: any) :: Plan<Set>
   end

   local function extended(state: PlanState, more: { Step }): PlanState
      local steps = table.clone(state.steps)
      for _, step in more do
         table.insert(steps, step)
      end
      return {
         steps = steps,
         slot = state.slot,
         subject = state.subject,
         inside = state.inside,
         selection = state.selection,
      }
   end

   function PlanMethods.filter(self: PlanState, condition: Expr<boolean>): Plan<Set>
      local copy = extended(self, { { key = false, expr = lift(condition) } })
      return makePlan(copy.steps, copy.slot, copy.subject, copy.inside, copy.selection)
   end

   function PlanMethods.about(self: PlanState, subject: number): Plan<Set>
      return makePlan(table.clone(self.steps), self.slot, subject, self.inside, self.selection)
   end

   function PlanMethods.within(self: PlanState, set: Set): Plan<Set>
      return makePlan(table.clone(self.steps), self.slot, self.subject, set, self.selection)
   end

   function PlanMethods.group(self: PlanState, ...: Expr<any>): Grouped
      local keys: { Step } = {}
      for index = 1, select("#", ...) do
         local key = select(index, ...)
         table.insert(keys, { key = true, expr = lift(key) })
      end
      assert(#keys >= 1 and #keys <= 4, "an entity plan groups by one to four keys")
      local state: GroupedState = { plan = extended(self, keys) }
      return (setmetatable(state, GroupedMethods) :: any) :: Grouped
   end

   function PlanMethods.count(self: PlanState): number
      return backend.count(compiled(self), self.inside)
   end

   function PlanMethods.ids(self: PlanState): { number }
      return backend.ids(compiled(self), self.inside)
   end

   function PlanMethods.nearest(self: PlanState, point: vector): number?
      return backend.nearest(compiled(self), point, self.inside)
   end

   function PlanMethods.set(self: PlanState): Set
      return backend.set(compiled(self), self.inside)
   end

   function PlanMethods.compiled(self: PlanState): Compiled
      return compiled(self)
   end

   function GroupedMethods.counts(self: GroupedState): { Group }
      return backend.groups(compiled(self.plan), false, self.plan.inside)
   end

   function GroupedMethods.ids(self: GroupedState): { Group }
      return backend.groups(compiled(self.plan), true, self.plan.inside)
   end

   function GroupedMethods.compiled(self: GroupedState): Compiled
      return compiled(self.plan)
   end

   local function column(col: any, subject: boolean): any
      return leaf(if subject then TAG_SUBJECT else TAG_LOAD, asNumber(col))
   end

   local function field(fieldId: any, subject: boolean): any
      return leaf(if subject then TAG_SUBJECT_FIELD else TAG_LOAD_FIELD, asNumber(fieldId))
   end

   local function component(componentId: any, subject: boolean, fields: { [string]: any }): any
      local handle = table.freeze(fields)
      componentMeta[handle] = { id = asNumber(componentId), subject = subject }
      return handle
   end

   local function plan(slot: number?, selection: boolean?): Plan<Set>
      return makePlan({}, slot, nil, nil, selection)
   end

   return table.freeze {
      column = column,
      field = field,
      component = component,
      plan = plan,
   }
end

return table.freeze { expr = expr, create = create }
