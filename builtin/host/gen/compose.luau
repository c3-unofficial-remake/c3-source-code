--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Makes the map generators of what the server entries registered: each generator's fields with the values
-- it offers, and its layout and generate run its steps in order. The
-- server runtime calls it once the entries ran, with the registrations in
-- the order they came; C# reads what it returns as each generator's
-- schema and its functions.

local Form = require "@host/gen/form"

type Value = {
   id: string,
   label: string?,
   label_value: string?,
   value: number?,
   data: { [string]: any }?,
   no_random: boolean?,
   hidden: boolean?,
   limits: { any }?,
   generators: { string }?,
}
type Field = {
   id: string,
   label: string?,
   kind: number,
   default: any,
   random: boolean?,
   minimum: number?,
   maximum: number?,
   step: number?,
}
type Step = {
   id: string,
   reads: { string }?,
   data: { [string]: { required: boolean?, check: ((any) -> string?)? } }?,
   run: (any) -> (),
}
type Use = string | { id: string, default: any }
type Generator = {
   id: string,
   label: string?,
   fields: { Use },
   steps: { string },
   layout: { string },
   limits: { any }?,
   more_starts: { any }?,
   transforms: { any }?,
}

-- The value data a step reads from one of its fields' values.
local function data_for(value: Value, step: string): any
   local data = value.data
   return if data then data[step] else nil
end

-- Whether a generator offers a value: the value is for it, and no step it
-- runs needs data the value lacks.
local function offered(value: Value, field: string, generator: string, steps: { Step }): boolean
   if value.hidden then
      return false
   end
   if value.generators and not table.find(value.generators, generator) then
      return false
   end
   for _, step in ipairs(steps) do
      local wants = step.data and step.data[field]
      if
         wants
         and wants.required
         and table.find(step.reads or {}, field)
         and data_for(value, step.id) == nil
      then
         return false
      end
   end
   return true
end

return function(
   fields: { Field },
   values: { { field: string, value: Value } },
   steps: { Step },
   generators: { Generator }
)
   local field_of: { [string]: Field } = {}
   for _, field in ipairs(fields) do
      field_of[field.id] = field
   end
   local step_of: { [string]: Step } = {}
   for _, step in ipairs(steps) do
      if type(step.run) ~= "function" then
         error(`the step '{step.id}' has no run function`, 0)
      end
      for _, read in ipairs(step.reads or {}) do
         if not field_of[read] then
            error(`the step '{step.id}' reads the field '{read}', which no addon declared`, 0)
         end
      end
      step_of[step.id] = step
   end
   local values_of: { [string]: { Value } } = {}
   for _, entry in ipairs(values) do
      if not field_of[entry.field] then
         error(
            `the value '{entry.value.id}' is of the field '{entry.field}', which no addon declared`,
            0
         )
      end
      local list = values_of[entry.field] or {}
      list[#list + 1] = entry.value
      values_of[entry.field] = list
   end
   -- A step's check of the data a value gives it, once.
   for _, step in ipairs(steps) do
      for field, wants in pairs(step.data or {}) do
         if wants.check then
            for _, value in ipairs(values_of[field] or {}) do
               local data = data_for(value, step.id)
               local problem = data ~= nil and wants.check(data)
               if problem then
                  error(
                     `the value '{value.id}' of '{field}' gives the step '{step.id}' data it cannot take: {problem}`,
                     0
                  )
               end
            end
         end
      end
   end

   local composed = {}
   for _, generator in ipairs(generators) do
      local function steps_named(ids: { string }, what: string): { Step }
         local list = {}
         for _, id in ipairs(ids) do
            list[#list + 1] = step_of[id]
               or error(
                  `the generator '{generator.id}' {what} the step '{id}', which no addon registered`,
                  0
               )
         end
         return list
      end
      local run_steps, layout_steps =
         steps_named(generator.steps or {}, "runs"),
         steps_named(generator.layout or {}, "lays out with")
      local all = table.clone(run_steps)
      for _, step in ipairs(layout_steps) do
         all[#all + 1] = step
      end

      local rows, used = {}, {} :: { [string]: Field }
      local offers: { [string]: { [string]: Value } } = {}
      local lists: { [string]: { Value } } = {}
      local uses: { Use } = table.clone(generator.fields or {})
      local base: { string } = {}
      for _, use in ipairs(uses) do
         base[#base + 1] = if type(use) == "string" then use else use.id
      end
      for _, transformer in ipairs(generator.transforms or {}) do
         for _, id in ipairs(transformer.fields or {}) do
            if not table.find(base, id) and not table.find(uses, id) then
               uses[#uses + 1] = id
            end
         end
      end
      for _, use in ipairs(uses) do
         local id = if type(use) == "string" then use else use.id
         local field = field_of[id]
            or error(
               `the generator '{generator.id}' shows the field '{id}', which no addon declared`,
               0
            )
         used[id] = field
         local choices, by_id, list = {}, {}, {}
         for _, value in ipairs(values_of[id] or {}) do
            if offered(value, id, generator.id, all) then
               list[#list + 1] = value
               choices[#choices + 1] = {
                  id = value.id,
                  label = value.label or value.id,
                  label_value = value.label_value,
                  value = value.value or #choices,
                  no_random = value.no_random,
                  limits = value.limits,
               }
               by_id[value.id] = value
            end
         end
         offers[id], lists[id] = by_id, list
         local default = if type(use) == "table" and use.default ~= nil
            then use.default
            else field.default
         if default ~= nil then
            default = tostring(default)
         end
         if field.kind == 0 and #choices == 0 then
            error(`the generator '{generator.id}' offers no value of the field '{id}'`, 0)
         end
         if
            default ~= nil
            and field.kind == 0
            and not by_id[default]
            and not (default == "random" and field.random)
         then
            default = nil
         end
         rows[#rows + 1] = {
            id = id,
            label = field.label or id,
            kind = field.kind,
            choices = choices,
            minimum = field.minimum or 0,
            maximum = field.maximum or 0,
            step = field.step or 0,
            default = default or "",
            random = field.random or false,
         }
      end
      for _, step in ipairs(all) do
         for _, read in ipairs(step.reads or {}) do
            if not used[read] then
               error(
                  `the generator '{generator.id}' runs the step '{step.id}', which reads '{read}' it does not show`,
                  0
               )
            end
         end
      end

      -- The run the steps share: the setup, each field's pick, the data a
      -- pick gives the step that runs, and the values the generator offers.
      local function begin(setup: any): any
         local picked: { [string]: any } = {}
         for id, field in pairs(used) do
            local text = setup.settings[id]
            if text == nil then
               -- A field the settings' resolve hides.
               continue
            elseif field.kind == 0 then
               picked[id] = offers[id][text] or error(`no value '{text}' of '{id}'`, 0)
            else
               picked[id] = tonumber(text)
            end
         end
         local run = { setup = setup, picked = picked, step = "" }
         function run.data(field: string): any
            local pick = picked[field]
            return if type(pick) == "table" then data_for(pick, run.step) else nil
         end
         function run.offered(field: string): { Value }
            return lists[field] or {}
         end
         return run
      end
      local function run_all(run: any, list: { Step })
         for _, step in ipairs(list) do
            run.step = step.id
            step.run(run)
         end
      end

      -- The settings form (form.luau): the generator's fields, and the ones
      -- its transformers may insert, with the values it offers.
      local catalogue: { [string]: any } = {}
      for _, row in ipairs(rows) do
         catalogue[row.id] = {
            id = row.id,
            kind = row.kind,
            random = row.random,
            values = lists[row.id],
            default = if row.default ~= ""
               then row.default
               elseif row.kind == 0 then lists[row.id][1].id
               else tostring(row.minimum),
         }
      end
      local resolve = Form.resolver(
         generator.id,
         catalogue,
         base,
         generator.limits or {},
         generator.transforms or {}
      )

      composed[#composed + 1] = {
         id = generator.id,
         label = generator.label or generator.id,
         fields = rows,
         limits = generator.limits,
         more_starts = generator.more_starts,
         resolve = resolve,
         layout = function(setup: any): { vector }
            local run = begin(setup)
            run_all(run, layout_steps)
            return run.starts or error(`the layout of '{generator.id}' gave no start points`, 0)
         end,
         generate = function(setup: any): any
            local run = begin(setup)
            run_all(run, run_steps)
            return run.map or error(`the steps of '{generator.id}' made no map`, 0)
         end,
      }
   end
   return composed
end
