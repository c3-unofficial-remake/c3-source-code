// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Bot;
using C3Gameplay;
using C3Navigation;
using C3Perception;
using C3World;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

namespace C3Presentation
{
    // The bot layers: what the bots of the
    // server in this process drew and know, on the ground, in the shapes of
    // C3DebugLines.
    public abstract class C3DebugBotLayer : C3DebugOverlayLayer
    {
        // Events fade out over this many game seconds.
        internal const float FadeSeconds = 4f;
        private const float Lift = 0.6f;
        private EntityQuery terrains;
        private EntityQuery maps;
        private EntityQuery clocks;
        private BlobAssetReference<C3CombatTerrainBlob> terrain;
        private BlobAssetReference<C3NavigationMapBlob> navigation;
        private C3SimulationClock clock;
        private Func<float2, float>? surface;

        private protected C3DebugBotLayer(string id, string title) : base(id, title)
        {
        }

        public override C3DebugOverlaySource DataSource => C3DebugOverlaySource.LocalServer;

        protected override void CreateQueries(EntityManager entities)
        {
            terrains = entities.CreateEntityQuery(ComponentType.ReadOnly<C3CombatTerrain>());
            maps = entities.CreateEntityQuery(ComponentType.ReadOnly<C3NavigationMap>());
            clocks = entities.CreateEntityQuery(ComponentType.ReadOnly<C3SimulationClock>());
        }

        protected override void ReleaseQueries()
        {
            terrains.Dispose();
            maps.Dispose();
            clocks.Dispose();
        }

        protected sealed override void DrawLines(World world, C3DebugLines lines)
        {
            if (world.GetExistingSystemManaged<C3BotSystem>() is not { } bots)
            {
                ShowStatus("The server has no bots.");
                return;
            }

            terrain = terrains.TryGetSingleton(out C3CombatTerrain combat) ? combat.Blob : default;
            navigation = maps.TryGetSingleton(out C3NavigationMap map) ? map.Blob : default;
            clock = clocks.TryGetSingleton(out C3SimulationClock current) ? current : default;
            if (world.GetExistingSystemManaged<C3TeamMemorySystem>() is { Grid: { Columns: > 0 } grid })
                lines.GroundOver(grid.Origin, new float2(grid.Columns, grid.Rows) * grid.CellSize);
            lines.Surface = surface ??= point => At(point).y;
            try
            {
                DrawBots(world, bots, lines);
            }
            finally
            {
                lines.Surface = null;
            }
        }

        private protected abstract void DrawBots(World world, C3BotSystem bots, C3DebugLines lines);

        private protected float3 At(float2 point) =>
            new(point.x, (terrain.IsCreated && navigation.IsCreated
                ? C3CombatMath.SurfaceHeight(ref terrain.Value, ref navigation.Value, point)
                : 0) + Lift, point.y);

        private protected float3 At(float x, float z) => At(new float2(x, z));

        // How much is left of something that happened at the tick: 1 at
        // once, 0 once it is the seconds old.
        private protected float Fade(double tick, float seconds = FadeSeconds) => clock.TicksPerSecond > 0
            ? math.saturate(1f - (float)((clock.Tick - tick) / clock.TicksPerSecond) / seconds)
            : 1f;

        // The bot that plays the slot, or null.
        internal static C3LuaBot? Seat(C3BotSystem bots, uint slot)
        {
            foreach (C3LuaBot bot in bots.Bots)
                if (bot.Slot == slot) return bot;
            return null;
        }

        // Why a layer shows no seat: none current, or a slot no bot plays.
        private protected static string NoSeat(uint slot) => slot == 0
            ? "No current slot: pick a seat on the Bots tab."
            : $"Slot {slot} plays no bot: pick a seat on the Bots tab.";

        // The colour at a share of its full strength, for translucent shapes.
        private protected static Color32 Alpha(Color32 color, float share) =>
            new(color.r, color.g, color.b, (byte)(255 * math.saturate(share)));

        private protected static Color32 Faded(Color32 color, float share)
        {
            Color32 grey = new(130, 130, 130, color.a);
            return Color32.Lerp(color, grey, math.saturate(share));
        }
    }

    // What the shown seat's last think drew (c3.draw), or every seat's:
    // lines as strokes, circles as discs, text as a label at its point,
    // cells as translucent areas by their share of the layer's highest value.
    public sealed class C3DebugBotDrawLayer : C3DebugBotLayer
    {
        private readonly C3DebugOverlayOption all;

        internal C3DebugBotDrawLayer() : base("bot-draw", "Bot drawing")
        {
            all = Option("All seats", false);
        }

        // Every seat's drawing, not only the shown seat's.
        public bool AllSeats
        {
            get => all.Value;
            set => all.Value = value;
        }

        // The shapes the last frame drew, and the seats they came from.
        public int Shapes { get; private set; }
        public SortedSet<uint> Seats { get; } = new();

        private protected override void DrawBots(World world, C3BotSystem bots, C3DebugLines lines)
        {
            Shapes = 0;
            Seats.Clear();
            uint shown = Overlays?.ShownSeat ?? 0;
            if (!all.Value && !bots.Drawings.ContainsKey(shown))
            {
                ShowStatus(Seat(bots, shown) == null ? NoSeat(shown) : $"Slot {shown} drew nothing.");
                return;
            }

            C3TeamMemorySystem? memory = world.GetExistingSystemManaged<C3TeamMemorySystem>();
            foreach ((uint slot, C3BotDrawing[] shapes) in bots.Drawings)
            {
                if (!all.Value && slot != shown) continue;
                Seats.Add(slot);
                foreach (C3BotDrawing shape in shapes) Draw(shape, memory, lines);
            }
        }

        private void Draw(C3BotDrawing shape, C3TeamMemorySystem? memory, C3DebugLines lines)
        {
            Color32 color = new((byte)(shape.Color >> 16), (byte)(shape.Color >> 8), (byte)shape.Color, 255);
            switch (shape.Shape)
            {
                case C3BotShape.Line:
                    lines.Stroke(At(shape.X, shape.Z), At(shape.ToX, shape.ToZ), color);
                    break;
                case C3BotShape.Circle:
                    lines.Disc(At(shape.X, shape.Z), shape.Radius, color, 0.12f);
                    break;
                case C3BotShape.Text:
                    float3 at = At(shape.X, shape.Z);
                    lines.Dot(at, color);
                    lines.Label(at, shape.Text ?? string.Empty, color);
                    break;
                case C3BotShape.Cells when shape.Cells != null && memory != null:
                    Cells(lines, memory.Grid, shape.Cells, color);
                    break;
                default:
                    return;
            }

            Shapes++;
        }

        private void Cells(C3DebugLines lines, C3PerceptionGrid grid, float[] values, Color32 color)
        {
            float highest = 0;
            foreach (float value in values) highest = math.max(highest, value);
            if (highest <= 0 || values.Length != grid.CellCount) return;
            for (int cell = 0; cell < values.Length; cell++)
            {
                if (values[cell] <= 0) continue;
                float2 low = grid.Origin + (float2)grid.Coordinates(cell) * grid.CellSize, high = low + grid.CellSize;
                lines.Area(low, high, Alpha(color, math.clamp(values[cell] / highest, 0.1f, 1f) * 0.55f));
            }
        }
    }

    // A layer of what one seat's team knows, from the turn's perception
    // index: the seat picked on the F3 window's Bots tab, fog-fair.
    public abstract class C3DebugPerceptionLayer : C3DebugBotLayer
    {
        private protected C3DebugPerceptionLayer(string id, string title) : base(id, title)
        {
        }

        private protected override void DrawBots(World world, C3BotSystem bots, C3DebugLines lines)
        {
            uint shown = Overlays?.ShownSeat ?? 0;
            if (Seat(bots, shown) is not { } seat)
            {
                ShowStatus(NoSeat(shown));
                return;
            }

            if (bots.IndexOf(seat.Slot) is not { } index)
            {
                ShowStatus("No perception index yet: the first turn builds it.");
                return;
            }

            int team = index.TeamOfSlot[(int)seat.Slot];
            if (team < 0 || !index.TryGetSection(team, out C3TeamSection section))
            {
                ShowStatus($"Seat {seat.Slot} has no team section yet.");
                return;
            }

            DrawTeam(bots, seat, index, section, lines);
        }

        private protected abstract void DrawTeam(C3BotSystem bots, C3LuaBot seat, C3PerceptionIndex index,
            in C3TeamSection section, C3DebugLines lines);

        // The perception cells around the view: first and last column in x,
        // first and last row in y.
        private protected static int4 ViewCells(in C3PerceptionGrid grid, C3DebugLines lines)
        {
            int2 last = new(grid.Columns - 1, grid.Rows - 1);
            int2 low = math.clamp((int2)math.floor((lines.View.xy - grid.Origin) / grid.CellSize), 0, last);
            int2 high = math.clamp((int2)math.floor((lines.View.zw - grid.Origin) / grid.CellSize), 0, last);
            return new int4(low.x, low.y, high.x, high.y);
        }

        private protected void Cell(C3DebugLines lines, in C3PerceptionGrid grid, int cell, Color32 color)
        {
            float2 low = grid.Origin + (float2)grid.Coordinates(cell) * grid.CellSize, high = low + grid.CellSize;
            lines.Area(low, high, color);
        }

        // Seconds since the tick, at the index's tick.
        private protected static float Age(C3PerceptionIndex index, double tick) =>
            index.TicksPerSecond > 0 ? (float)((index.Tick - tick) / index.TicksPerSecond) : 0;
    }

    // The static layer: area borders by area, chokes from end to end, and
    // base spots as rings of their room.
    public sealed class C3DebugBotAreasLayer : C3DebugPerceptionLayer
    {
        private static readonly Color32 Choke = new(255, 150, 40, 255);
        private static readonly Color32 Spot = new(90, 255, 120, 255);
        private readonly C3DebugOverlayOption areas;
        private readonly C3DebugOverlayOption chokes;
        private readonly C3DebugOverlayOption spots;

        internal C3DebugBotAreasLayer() : base("bot-areas", "Bot areas, chokes and base spots")
        {
            areas = Option("Area borders", true);
            chokes = Option("Chokes", true);
            spots = Option("Base spots", true);
        }

        private protected override void DrawTeam(C3BotSystem bots, C3LuaBot seat, C3PerceptionIndex index,
            in C3TeamSection section, C3DebugLines lines)
        {
            C3PerceptionAreas layer = index.Map.Areas;
            C3PerceptionGrid grid = index.Grid;
            if (areas.Value && layer.Cells.Length == grid.CellCount)
            {
                int4 view = ViewCells(grid, lines);
                for (int row = view.y; row <= view.w; row++)
                for (int column = view.x; column <= view.z; column++)
                {
                    int cell = row * grid.Columns + column;
                    float2 low = grid.Origin + new float2(column, row) * grid.CellSize, high = low + grid.CellSize;
                    if (column + 1 < grid.Columns && Border(layer.Cells[cell], layer.Cells[cell + 1], out Color32 right))
                        lines.Stroke(At(high.x, low.y), At(high), right, 3f);
                    if (row + 1 < grid.Rows && Border(layer.Cells[cell], layer.Cells[cell + grid.Columns], out Color32 next))
                        lines.Stroke(At(low.x, high.y), At(high), next, 3f);
                }
            }

            if (chokes.Value)
                foreach (ChokeRow choke in layer.Chokes)
                {
                    if (!lines.InView(new float2(choke.X, choke.Z), choke.Width)) continue;
                    lines.Stroke(At(choke.LeftX, choke.LeftZ), At(choke.RightX, choke.RightZ), Choke, 6f);
                    lines.Label(At(choke.X, choke.Z), $"Choke {choke.Id}: {choke.Width:0} m", Choke);
                }

            if (spots.Value)
                foreach (C3BaseSpot spot in layer.Spots)
                {
                    if (!lines.InView(new float2(spot.X, spot.Z), spot.Room)) continue;
                    float3 at = At(spot.X, spot.Z);
                    // Rooms overlap by the dozen: a fill would tint the
                    // whole start region.
                    lines.Ring(at, spot.Room, Spot);
                    lines.Dot(at, Spot);
                    lines.Label(at, $"Base spot {spot.Id}", Spot);
                }
        }

        // Two cells of different areas, coloured by the higher one.
        private static bool Border(int area, int other, out Color32 color)
        {
            int higher = math.max(area, other);
            color = C3DebugTopologyLayer.Regions[higher % C3DebugTopologyLayer.Regions.Length];
            return area != other && higher > 0;
        }
    }

    // A medium's danger field, shaded by each cell's share of the highest:
    // the total, or the sum of the weapon kinds ticked.
    public sealed class C3DebugBotDangerLayer : C3DebugPerceptionLayer
    {
        private static readonly Color32 Danger = new(255, 50, 30, 255);
        private readonly C3DebugOverlayOption water;
        private readonly C3DebugOverlayOption[] kinds;

        internal C3DebugBotDangerLayer() : base("bot-danger", "Bot danger")
        {
            water = Option("On water (else on land)", false);
            kinds = new[] { Option("Melee only", false), Option("Ranged only", false), Option("Artillery only", false) };
        }

        private protected override void DrawTeam(C3BotSystem bots, C3LuaBot seat, C3PerceptionIndex index,
            in C3TeamSection section, C3DebugLines lines)
        {
            C3PerceptionGrid grid = index.Grid;
            int cells = grid.CellCount;
            C3PerceptionLayer total = water.Value ? C3PerceptionLayer.WaterDanger : C3PerceptionLayer.LandDanger;
            Span<int> layers = stackalloc int[3];
            int count = 0;
            for (int kind = 0; kind < kinds.Length; kind++)
                if (kinds[kind].Value)
                    layers[count++] = (int)total + (C3PerceptionLayer.LandDangerMelee - C3PerceptionLayer.LandDanger) + kind;
            if (count == 0) layers[count++] = (int)total;
            ReadOnlySpan<float> values = section.Layers.Span;
            if (values.Length < (int)C3PerceptionLayer.Count * cells) return;

            float Value(int cell, ReadOnlySpan<float> all, ReadOnlySpan<int> chosen)
            {
                float sum = 0;
                foreach (int layer in chosen) sum += all[layer * cells + cell];
                return sum;
            }

            ReadOnlySpan<int> picked = layers[..count];
            float highest = 0;
            for (int cell = 0; cell < cells; cell++) highest = math.max(highest, Value(cell, values, picked));
            if (highest <= 0)
            {
                ShowStatus("No known fire reaches any cell.");
                return;
            }

            // Every cell, not only those in view: the ground overlay then
            // uploads only when the cells change, not as the camera pans.
            for (int row = 0; row < grid.Rows; row++)
            for (int column = 0; column < grid.Columns; column++)
            {
                int cell = row * grid.Columns + column;
                float value = Value(cell, values, picked);
                if (value <= 0) continue;
                Cell(lines, grid, cell, Alpha(Danger, math.clamp(value / highest, 0.1f, 1f) * 0.5f));
            }
        }
    }

    // The team's known objects of other slots and the armies, its own too:
    // own green, hostile red, others blue, fading to grey with the
    // sighting's age, a remembered object on a post as tall as it is old;
    // an army a disc with an arrow to where it heads and a label.
    public sealed class C3DebugBotKnownLayer : C3DebugPerceptionLayer
    {
        private static readonly Color32 Own = new(90, 255, 140, 255);
        private static readonly Color32 Hostile = new(255, 70, 50, 255);
        private static readonly Color32 Other = new(80, 160, 255, 255);
        // A post grows this many metres a second of age, up to the mobile
        // sighting limit.
        private const float PostPerSecond = 0.15f;
        // An army's arrow reaches where it would be this many seconds on.
        private const float AheadSeconds = 8f;
        private readonly C3DebugOverlayOption objects;
        private readonly C3DebugOverlayOption armies;

        internal C3DebugBotKnownLayer() : base("bot-known", "Bot known enemies and armies")
        {
            objects = Option("Known objects", true);
            armies = Option("Armies", true);
        }

        private protected override void DrawTeam(C3BotSystem bots, C3LuaBot seat, C3PerceptionIndex index,
            in C3TeamSection section, C3DebugLines lines)
        {
            float limit = (float)C3PerceptionRules.MobileSightingSeconds;
            if (objects.Value)
                foreach (SeenRow known in section.Known.Span)
                {
                    if (!lines.InView(new float2(known.X, known.Z))) continue;
                    float age = known.Visible ? 0 : Age(index, known.SeenTick);
                    Color32 color = Faded(known.Hostile ? Hostile : Other, age / limit);
                    float3 at = At(known.X, known.Z);
                    lines.Dot(at, color, known.Visible ? 4f : 3f);
                    if (!known.Visible) lines.Line(at, at + new float3(0, 0.3f + math.min(age, limit) * PostPerSecond, 0), color);
                }

            if (armies.Value)
                foreach (ArmyRow army in section.Armies.Span)
                {
                    if (!lines.InView(new float2(army.X, army.Z), army.Radius)) continue;
                    float age = Age(index, army.SeenTick);
                    Color32 color = Faded(army.Relation switch
                    {
                        C3BotRelation.Own => Own,
                        C3BotRelation.Hostile => Hostile,
                        _ => Other
                    }, age / limit);
                    float3 centre = At(army.X, army.Z);
                    lines.Disc(centre, math.max(army.Radius, 1f), color, 0.05f);
                    float2 velocity = new(army.VelocityX, army.VelocityZ);
                    if (math.lengthsq(velocity) > 0.04f)
                        lines.Arrow(centre, At(new float2(army.X, army.Z) + velocity * AheadSeconds), color, 6f);
                    lines.Label(centre, $"{army.Relation} army {army.Id}: {army.Units}", color);
                }
        }
    }

    // The team's resource patches as discs and deposits as dots, in their
    // kind's colour; grey while not in sight, a taken deposit ringed.
    public sealed class C3DebugBotResourcesLayer : C3DebugPerceptionLayer
    {
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly Color32[] Kinds =
        {
            new(140, 230, 60, 255), new(170, 110, 50, 255), new(200, 200, 200, 255),
            new(255, 215, 40, 255), new(120, 170, 220, 255), new(60, 60, 60, 255)
        };

        internal C3DebugBotResourcesLayer() : base("bot-resources", "Bot resource patches and deposits")
        {
        }

        private protected override void DrawTeam(C3BotSystem bots, C3LuaBot seat, C3PerceptionIndex index,
            in C3TeamSection section, C3DebugLines lines)
        {
            float tile = index.Grid.CellSize * C3PerceptionRules.PatchCells;
            foreach (PatchRow patch in section.Patches.Span)
            {
                if (!lines.InView(new float2(patch.X, patch.Z), tile)) continue;
                Color32 color = Faded(Kinds[(int)patch.Kind % Kinds.Length], patch.Visible ? 0 : 0.6f);
                lines.Disc(At(patch.X, patch.Z), math.clamp(math.sqrt(patch.Resources), 1f, tile * 0.5f), color, 0.06f, 3f);
            }

            foreach (DepositRow deposit in section.Deposits.Span)
            {
                if (!lines.InView(new float2(deposit.X, deposit.Z))) continue;
                Color32 color = Faded(Kinds[(int)deposit.Kind % Kinds.Length], deposit.Visible ? 0 : 0.6f);
                float3 at = At(deposit.X, deposit.Z);
                lines.Dot(at, color, 6f);
                if (!deposit.Free) lines.Ring(at, 2.5f, color, 3f);
            }
        }
    }

    // The cells the team explored, and the ones it sees now stronger.
    public sealed class C3DebugBotExploredLayer : C3DebugPerceptionLayer
    {
        private static readonly Color32 Explored = new(110, 150, 255, 25);
        private static readonly Color32 Visible = new(110, 200, 255, 50);
        private readonly C3DebugOverlayOption visible;

        internal C3DebugBotExploredLayer() : base("bot-explored", "Bot explored cells")
        {
            visible = Option("Seen now", true);
        }

        private protected override void DrawTeam(C3BotSystem bots, C3LuaBot seat, C3PerceptionIndex index,
            in C3TeamSection section, C3DebugLines lines)
        {
            C3PerceptionGrid grid = index.Grid;
            ReadOnlySpan<byte> explored = section.Explored.Span, seen = section.Visible.Span;
            if (section.Revealed) ShowStatus("The team's fog is lifted: every cell is seen.");
            // Every cell, not only those in view: the ground overlay then
            // uploads only when the cells change, not as the camera pans.
            for (int row = 0; row < grid.Rows; row++)
            for (int column = 0; column < grid.Columns; column++)
            {
                int cell = row * grid.Columns + column;
                if (visible.Value && cell < seen.Length && seen[cell] != 0) Cell(lines, grid, cell, Visible);
                else if (cell < explored.Length && explored[cell] != 0) Cell(lines, grid, cell, Explored);
            }
        }
    }

    // The commands the seat sent in its last few seconds of thinks, as
    // recorded while the bot debugger is open: an arrow from the centre of
    // the units given it to where it sends them, with what it is, fading.
    public sealed class C3DebugBotOrdersLayer : C3DebugPerceptionLayer
    {
        // Longer than events: a bot may think over several seconds between
        // commands, and the arrow shortens as the units go.
        private const float OrderSeconds = 12f;
        private static readonly Color32 Move = new(80, 200, 255, 255);
        private static readonly Color32 Attack = new(255, 70, 50, 255);
        private static readonly Color32 Work = new(255, 215, 40, 255);
        private readonly Dictionary<double, float2> places = new();

        internal C3DebugBotOrdersLayer() : base("bot-orders", "Bot orders")
        {
        }

        // The orders the last frame drew.
        public int Shown { get; private set; }

        private protected override void DrawTeam(C3BotSystem bots, C3LuaBot seat, C3PerceptionIndex index,
            in C3TeamSection section, C3DebugLines lines)
        {
            Shown = 0;
            if (bots.Trace.Of(seat.Slot) is not { Thinks: { Count: > 0 } thinks })
            {
                ShowStatus("No thinks recorded: the bot debugger records while it is open.");
                return;
            }

            places.Clear();
            foreach (OwnRow own in section.Own.Span) places[own.Id] = new float2(own.X, own.Z);
            foreach (SeenRow known in section.Known.Span) places.TryAdd(known.Id, new float2(known.X, known.Z));
            foreach (C3BotTrace.Think think in thinks)
            {
                float left = Fade(think.Tick, OrderSeconds);
                if (left <= 0) continue;
                foreach (C3BotOrder order in think.Orders)
                {
                    float2 sum = 0;
                    int count = 0;
                    foreach (ulong unit in order.Units)
                        if (places.TryGetValue(unit, out float2 place))
                        {
                            sum += place;
                            count++;
                        }

                    if (count == 0 || !Target(order, section, out float2 target, out string name, out Color32 color)) continue;
                    float2 from = sum / count;
                    if (!lines.InView(from) && !lines.InView(target)) continue;
                    color.a = (byte)(255 * left);
                    lines.Arrow(At(from), At(target), color);
                    lines.Label(At(target), $"{name} ({count})", color);
                    Shown++;
                }
            }
        }

        private bool Target(C3BotOrder order, in C3TeamSection section, out float2 target, out string name, out Color32 color)
        {
            (target, name, color) = (default, string.Empty, Move);
            if (order.Patch != 0)
            {
                (name, color) = ("Gather", Work);
                foreach (PatchRow patch in section.Patches.Span)
                    if (patch.Id == order.Patch)
                    {
                        target = new float2(patch.X, patch.Z);
                        return true;
                    }

                return false;
            }

            switch (order.Payload)
            {
                case C3MoveFormationCommand move:
                    (target, name) = (move.TargetPosition, move.Patrol ? "Patrol" : "Move");
                    return true;
                case C3AttackEntitiesCommand attack:
                    (name, color) = ("Attack", Attack);
                    return places.TryGetValue(attack.TargetEntityId.Value, out target);
                case C3CombatEntitiesCommand combat:
                    (name, color) = (combat.Kind.ToString(), Attack);
                    return places.TryGetValue(combat.TargetEntityId.Value, out target);
                case C3GatherEntitiesCommand gather:
                    (name, color) = ("Gather", Work);
                    return places.TryGetValue(gather.TargetEntityId.Value, out target);
                case C3ConstructBuildingCommand construct:
                    (name, color) = ("Build", Work);
                    C3ConstructionTarget site = construct.Target;
                    if (site.Kind == C3ConstructionTargetKind.Ground) target = site.GroundPosition;
                    else if (site.Sites.Count > 0) target = site.Sites[0];
                    // A deposit or an existing building, by its id.
                    else return places.TryGetValue(site.DepositEntityId.Value, out target);
                    return true;
                default:
                    return false;
            }
        }
    }

    // The events the seat was handed, where they happened, as recorded while
    // the bot debugger is open: a ring that widens and a label, fading out
    // over a few seconds, events of a kind close together as one. Losses
    // red, gains green, the rest yellow.
    public sealed class C3DebugBotEventsLayer : C3DebugPerceptionLayer
    {
        private static readonly Color32 Loss = new(255, 70, 50, 255);
        private static readonly Color32 Gain = new(90, 255, 140, 255);
        private static readonly Color32 Notice = new(255, 215, 40, 255);
        // Metres a ring widens a second.
        private const float Spread = 0.6f;
        // Events of a kind this close together share one mark.
        private const float GroupMetres = 8f;
        private readonly Dictionary<(C3BotEventKind, int2), (float2 Sum, int Count, float Left)> groups = new();

        internal C3DebugBotEventsLayer() : base("bot-events", "Bot events")
        {
        }

        // The events the last frame drew.
        public int Shown { get; private set; }

        private protected override void DrawTeam(C3BotSystem bots, C3LuaBot seat, C3PerceptionIndex index,
            in C3TeamSection section, C3DebugLines lines)
        {
            Shown = 0;
            if (bots.Trace.Of(seat.Slot) is not { Events: { Count: > 0 } events })
            {
                ShowStatus("No events recorded: the bot debugger records while it is open.");
                return;
            }

            // One mark a kind in each cell, at the newest event's fade.
            groups.Clear();
            foreach (var (_, row) in events)
            {
                if (row.X == 0 && row.Z == 0 || !lines.InView(new float2(row.X, row.Z))) continue;
                float left = Fade(row.Tick);
                if (left <= 0) continue;
                (C3BotEventKind, int2) key = (row.Kind, (int2)math.floor(new float2(row.X, row.Z) / GroupMetres));
                groups.TryGetValue(key, out (float2 Sum, int Count, float Left) group);
                groups[key] = (group.Sum + new float2(row.X, row.Z), group.Count + 1, math.max(group.Left, left));
            }

            foreach (((C3BotEventKind kind, int2 _), (float2 sum, int count, float left)) in groups)
            {
                Color32 color = kind switch
                {
                    C3BotEventKind.Died or C3BotEventKind.Attacked or C3BotEventKind.Refused or C3BotEventKind.OrderFailed
                        or C3BotEventKind.ArmyLost or C3BotEventKind.ArmyDestroyed => Loss,
                    C3BotEventKind.Made or C3BotEventKind.Finished or C3BotEventKind.SeenDying or
                        C3BotEventKind.ArmyAppeared or C3BotEventKind.ResearchFinished => Gain,
                    _ => Notice
                };
                color.a = (byte)(255 * left);
                float3 at = At(sum / count);
                lines.Ring(at, 1.5f + (1f - left) * FadeSeconds * Spread, color);
                lines.Dot(at, color);
                lines.Label(at, count > 1 ? $"{kind} x{count}" : kind.ToString(), color);
                Shown++;
            }
        }
    }
}
