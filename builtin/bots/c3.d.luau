-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The bot API as a bot's script sees it: the globals the
-- server sets before the script loads, group by group. Row sets and
-- records are typed in the generated records file.
--
-- Every call answers in place, from any coroutine of the script, without
-- yielding: it reads the index the server built at the turn's start, the
-- seat's brief and its own events. A query answers with a row set: one
-- buffer and a count, read as set:field(index), index from 1. A point on
-- the ground is a vector, vector.create(x, 0, z), read as .x and .z; a
-- row's position and its other points read as one. Nothing it
-- answers names what the seat's team has not seen. A call the script got
-- wrong raises with the reason, as does a table with a field its type
-- does not declare. Every filter key is optional; at is the
-- point radius draws a circle round and nearest and route sort from, and
-- a filter with any of those and no at raises.

-- The seat with the package's options as strings, what the match set over them.
export type BotSeat = Seat & { options: { [string]: string } }

-- c3.own.objects. changed: a tick, only rows that changed after it.
export type OwnFilter = {
    class: C3BotObjectClass?,
    definition: number?,
    idle: boolean?,
    activity: C3UnitActivityKind?,
    -- A resource kind, or -1 for rows gathering none.
    gathered: (C3ResourceKind | number)?,
    army: number?,
    squad: number?,
    landmass: number?,
    changed: number?,
    at: vector?,
    radius: number?,
    nearest: boolean?,
    limit: number?,
}

-- c3.seen.objects.
export type SeenFilter = {
    owner: number?,
    hostile: boolean?,
    class: C3BotObjectClass?,
    visible: boolean?,
    at: vector?,
    radius: number?,
    nearest: boolean?,
    limit: number?,
}

-- c3.query.cluster: the own rows (own = true) or the seen ones the rest
-- picks, as OwnFilter and SeenFilter read them.
export type ClusterFilter = {
    own: boolean?,
    class: C3BotObjectClass?,
    definition: number?,
    idle: boolean?,
    activity: C3UnitActivityKind?,
    army: number?,
    squad: number?,
    landmass: number?,
    owner: number?,
    hostile: boolean?,
    visible: boolean?,
    at: vector?,
    radius: number?,
    limit: number?,
}

-- c3.seen.armies. strength: the least.
export type ArmyFilter = {
    owner: number?,
    relation: C3BotRelation?,
    medium: C3ObjectMedium?,
    strength: number?,
    at: vector?,
    radius: number?,
    nearest: boolean?,
    limit: number?,
}

-- c3.seen.patches. resources: the least; route: nearest by land route from at.
export type PatchFilter = {
    kind: C3ResourceKind?,
    landmass: number?,
    resources: number?,
    at: vector?,
    radius: number?,
    nearest: boolean?,
    route: boolean?,
    limit: number?,
}

-- c3.seen.deposits.
export type DepositFilter = {
    kind: C3ResourceKind?,
    landmass: number?,
    free: boolean?,
    at: vector?,
    radius: number?,
    nearest: boolean?,
    limit: number?,
}

-- c3.map.shores.
export type ShoreFilter = {
    landmass: number?,
    water: number?,
    at: vector?,
    radius: number?,
    nearest: boolean?,
    limit: number?,
}

-- c3.map.chokes.
export type ChokeFilter = {
    area: number?,
    landmass: number?,
    narrowest: boolean?,
    at: vector?,
    radius: number?,
    nearest: boolean?,
    limit: number?,
}

-- c3.query.base_spots. danger: the highest.
export type BaseSpotFilter = {
    landmass: number?,
    area: number?,
    danger: number?,
    at: vector?,
    radius: number?,
    nearest: boolean?,
    route: boolean?,
    limit: number?,
}

-- c3.query.build_points: where a building of the definition fits round at,
-- min_radius to max_radius (default 0 to 24, at most 128) away. clearance
-- (default 0, at most 16): only where the ground that near the point is
-- free as the team knows it, of blocked ground, buildings, resources,
-- deposits and trees; units do not count. A mill wants
-- c3.engine.mill_field_reach of it for its fields. A mine's site is its
-- deposit's, whatever the clearance.
export type BuildPointFilter = {
    definition: number,
    at: vector,
    min_radius: number?,
    max_radius: number?,
    clearance: number?,
    landmass: number?,
    danger: number?,
    limit: number?,
}

-- c3.query.placement: exactly one of sites, ground points a building of
-- the definition is laid at in order as a construct command's sites, and
-- wall, a wall line's cells in order as a construct command's wall gives
-- them (each next to the last, whole numbers). Each answers its placement
-- (Enums.ConstructionPlacementResult) by the server's own placement rule
-- over what the team knows: the static map, the buildings and walls it
-- owns, sees or remembers, the units it sees and the resources it knows.
-- A site that fits holds its ground from the sites after it. A building or
-- unit the team has not seen is the order's to find, and its reply names
-- it. The query checks neither builders, access nor price, and a call
-- checks a bounded number of sites or cells.
export type PlacementFilter = {
    definition: number,
    sites: { vector }?,
    wall: { vector }?,
}

-- c3.query.safe_point: the nearest point round at under the danger below.
export type SafePointFilter = {
    at: vector,
    radius: number?,
    below: number?,
    medium: C3ObjectMedium?,
    landmass: number?,
}

-- c3.query.route. danger_weight: a cell costs 1 + weight * its danger
-- more, so the route goes round fire; known_buildings: the buildings and
-- walls the team knows close their ground; waypoints: list the chokes and
-- turning cells along the route and its end.
export type RouteOptions = {
    medium: C3ObjectMedium?,
    danger_weight: number?,
    known_buildings: boolean?,
    waypoints: boolean?,
}

export type Route = {
    reachable: boolean,
    length: number,
    -- The worst danger along it.
    danger: number,
    waypoints: { vector }?,
}

-- The fire known hostile weapons bring on a target of the medium at a
-- point: total, by source, by weapon kind (a weapon's dead ground is not in
-- its fire), and hostile strength.
export type Danger = {
    total: number,
    buildings: number,
    ships: number,
    units: number,
    melee: number,
    ranged: number,
    artillery: number,
    strength: number,
}

export type DangerArea = { highest: number, mean: number }

-- Places a base fits, and a buffer of float32: each spot's land route from
-- every row of c3.map.starts(), spot by spot; -1 from a start not known.
export type BaseSpots = { spots: BaseSpotRows, routes: buffer }

-- An army's row, or what became of it: "merged" (into the army into),
-- "lost" from sight or "destroyed" in sight.
export type ArmyLookup = { army: ArmyRows?, fate: string?, into: number? }

-- The seat's objects of a definition: all, completed, queued in production.
export type OwnCount = { all: number, completed: number, queued: number }

export type Clock = {
    -- The tick the server plays now.
    tick: number,
    turn: number,
    -- The tick the seat's index was built at: its team's first start this turn.
    index_tick: number,
    ticks_per_second: number,
    -- The ticks between two thinks.
    turn_ticks: number,
}

-- What c3.draw takes: text at a point, a line at to, a circle at a
-- radius, or cells (a buffer of float32 by perception cell); color 0xRRGGBB.
export type Shape = {
    at: vector?,
    text: string?,
    to: vector?,
    radius: number?,
    cells: buffer?,
    color: number?,
}

-- The match's rules: each rule's value by its key, and the tick peace ends.
export type BotRules = { settings: { [string]: string }, peace_end_tick: number }

-- The public map: the grid in coarse cells row by row from the corner,
-- its areas and the queries over it.
export type BotMap = {
    columns: number,
    rows: number,
    cell_size: number,
    -- The corner.
    origin: vector,
    -- A byte by cell: 0 land, 1 water, 2 blocked.
    cells: buffer,
    -- An int32 by cell: its landmass or water body.
    regions: buffer,
    -- cells: an int32 by cell, its area or 0; rims: an int32 list of each
    -- area's choke ids, from its rim (0-based), chokes of them.
    areas: { cells: buffer, areas: AreaRows, rims: buffer },
    -- The starts as the seat's player knows them this turn: a row a slot,
    -- with its team and relation as the roster shows them, its result, and
    -- its score, -1 where the match hides it. known: the player knows
    -- where it is (its own and allies' always, an enemy's where the room's
    -- full preview showed it or the team explored it); position zero
    -- otherwise.
    starts: () -> StartRows,
    -- Where land meets a water body.
    shores: (filter: ShoreFilter?) -> ShoreRows,
    -- Narrow ground between two areas.
    chokes: (filter: ChokeFilter?) -> ChokeRows,
}

-- A list of the gameplay data, read by position or by a row's id; a row is
-- built the first time it is read and kept.
export type DataList<T> = { [number | string]: T }

-- A definition rows name by its index: its name, nation/member, the
-- nation's member and that member's object.
export type BotDefinition = {
    name: string,
    index: number,
    nation: string,
    member: C3NationMemberView,
    object: C3ObjectDefinitionView,
    -- Its walking speed in world units a second before speed research,
    -- from the motion timing the simulation moves it by; 0 if it does not walk.
    speed: number,
}

-- A formation, with the number squads and create_squad name it by.
export type BotFormation = C3FormationDefinitionView & { number: number }

-- The gameplay data, read-only, every field there, a
-- reference as the id of the row it names; definitions bridges a row's
-- definition index (or name) to it.
export type BotData = {
    objects: DataList<C3ObjectDefinitionView>,
    nations: DataList<C3NationDefinitionView>,
    weapons: DataList<C3WeaponDefinitionView>,
    projectiles: DataList<C3ProjectileDefinitionView>,
    formations: DataList<BotFormation>,
    sound_cues: DataList<C3SoundCueDefinitionView>,
    starts: DataList<C3StartDefinitionView>,
    presets: C3MatchPresetDataView,
    rules: C3GameRulesView,
    vanilla_map: C3VanillaMapTagsView,
    definitions: DataList<BotDefinition>,
}

declare c3: {
    seat: BotSeat,
    -- The engine's rules that are no gameplay data.
    engine: EngineRules,
    rules: BotRules,
    -- The gameplay data, each record built when the script first reads it.
    data: BotData,

    -- What the seat owns, whole.
    own: {
        -- Stock, population, housing, famine, peace, result, market rates
        -- (buy, sell by resource order) and the peasants by what they do.
        economy: () -> Economy,
        -- By a definition's index or name.
        count: (definition: number | string) -> OwnCount,
        objects: (filter: OwnFilter?) -> OwnRows,
        -- One own object, or nil.
        object: (id: number) -> OwnRows?,
        -- formation (its record's number), members alive, size (the
        -- formation's troops), standing (every member stands its ground)
        -- and progress (0 to 1: at 1 the formation's standing bonuses hold).
        squads: () -> SquadRows,
        squad_members: (id: number) -> { number },
        -- An own army's units.
        army_members: (id: number) -> { number },
        -- The orders queued in the seat's hosts, or in one host, each
        -- host's head first: host, product (a definition), amount (items
        -- left), endless (it repeats without end, waiting while food is
        -- below c3.engine.endless_food_reserve) and progress (the head's).
        queue: (host: number?) -> QueueRows,
        -- A host's menu by its id or its definition; with construction
        -- true, what a builder of it builds.
        menu: (host: number, construction: boolean?) -> HostOptions?,
    },

    -- What the seat's team sees or saw of other slots, kept in its memory.
    seen: {
        -- Whether the team's fog is lifted across the whole map.
        revealed: () -> boolean,
        objects: (filter: SeenFilter?) -> SeenRows,
        -- Nonnegative float64 weights at definition index * 8, including zero.
        -- Returns the sum and weighted centre, or nil for a zero sum.
        weighted_sum: (filter: SeenFilter?, weights: buffer) -> (number, vector?),
        -- Another slot's object as the team knows it, or nil.
        object: (id: number) -> SeenRows?,
        -- What the team knows a slot has, by definition.
        census: (slot: number) -> CensusRows,
        -- The known units grouped, own ones too, with ids that last.
        armies: (filter: ArmyFilter?) -> ArmyRows,
        army: (id: number) -> ArmyLookup,
        -- Resource patches: one kind in one patch tile.
        patches: (filter: PatchFilter?) -> PatchRows,
        -- Mine deposits.
        deposits: (filter: DepositFilter?) -> DepositRows,
    },

    map: BotMap,

    -- What the server works out on the spot from the map and the team's
    -- knowledge.
    query: {
        route: (from: vector, to: vector, options: RouteOptions?) -> Route,
        -- A buffer of float32 by cell: the route length from the point, -1
        -- where the medium does not reach.
        distances: (from: vector, medium: C3ObjectMedium?) -> buffer,
        -- Interpolated terrain elevation at x/z, including unexplored ground.
        ground_height: (point: vector) -> number,
        danger: (point: vector, medium: C3ObjectMedium?) -> Danger,
        -- The highest and the mean danger in the circle.
        danger_area: (point: vector, radius: number, medium: C3ObjectMedium?) -> DangerArea,
        -- The known hostile sources whose fire reaches a target of the
        -- medium at the point, nearest first: past their dead ground,
        -- within their reach.
        fire_sources: (point: vector, medium: C3ObjectMedium?, limit: number?) -> SourceRows,
        -- Rows grouped on the spot, joined when nearer than gap; no ids
        -- and no history: armies have those.
        cluster: (filter: ClusterFilter?, gap: number) -> ClusterRows,
        safe_point: (filter: SafePointFilter) -> vector?,
        -- A buffer of one whole layer by cell: "visible" and "explored" (a
        -- byte), "danger_land", "danger_water", each of them by weapon
        -- kind ("danger_land_melee", "_ranged", "_artillery", the same for
        -- water), "hostile_strength" and "own_strength" (float32).
        layer: (name: string) -> buffer,
        -- Points where a building fits, nearest first, as the team knows
        -- the ground. Build at one with a plain construct command.
        build_points: (filter: BuildPointFilter) -> BuildPointRows,
        -- Each site or wall cell as an order would find it, from what the
        -- team knows.
        placement: (filter: PlacementFilter) -> PlacementRows,
        -- Places a base fits, with what the team knows in reach.
        base_spots: (filter: BaseSpotFilter?) -> BaseSpots,
    },

    turn: () -> Clock,
    -- What happened since the seat's last think. A SlotResult row names a
    -- slot whose result changed: slot, and other its Enums.PlayerResult now.
    events: () -> EventRows,

    -- Commands as { { move = {...} }, { gather = {...} }, ... }; a unit
    -- command may name an own army for its units, and a gather a patch.
    -- Ferries: board (units walk aboard a moored ferry), land (ferries sail
    -- to a shore of c3.map.shores and moor, each at a free landing point
    -- picked when the command is admitted) and unload (all aboard, or an
    -- amount of one definition). Returns each command's number. A malformed
    -- command raises, and none of its batch is sent.
    submit: (commands: { Command }) -> { number },
    -- One command of a kind: c3.command.move({ unit_ids = ..., to = ... }),
    -- c3.command.gather(...), and so on. Returns its number.
    command: BotCommands,
    -- What the bot decided and why, kept in the match file.
    report: (kind: string, fields: { [string]: string | number | boolean }) -> (),
    -- Draws for the people watching, never for the bot; what a think draws
    -- lasts until the seat's next think.
    draw: (shape: Shape) -> (),
    -- A line of the seat's log in the match file.
    log: (...any) -> (),
}

-- c3.log.
declare print: (...any) -> ()
