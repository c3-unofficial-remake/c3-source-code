--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Host-independent expression combinators for entity plans (@engine/client/entities
-- and @engine/server/entities). All operators live here (E.eq, E.ne, E.lt,
-- E.and_, E.has, E.enabled, E.count, ...) so they are shared across hosts and
-- never collide with ECS component or field names.

local plans = require "@lib/entity_plans"

export type Expr<T> = plans.Expr<T>
export type Component = plans.Component
export type EnableableComponent = plans.EnableableComponent
export type BufferComponent = plans.BufferComponent
export type Combinators = plans.Combinators

return plans.expr
