// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Gameplay;
using C3Bot;
using C3World;
using Unity.Mathematics;

namespace C3Perception
{
    // The host settings the built aggregates rest on:
    // stable army ids and the danger field depend on them, so a script
    // tunes around them with its own grouping, not by changing them.
    internal static class C3PerceptionRules
    {
        // A resource patch is one kind in a tile of this many perception
        // cells on a side.
        public const int PatchCells = 4;
        // A mobile sighting older than this leaves armies and the danger
        // field: where it stood no longer says where it is.
        public const double MobileSightingSeconds = 30;
        // Cells of one slot and medium join an army when this many cells
        // apart or fewer: adjacent, bridging one empty cell.
        public const int ArmyReach = 2;
        public const int ResourceKinds = 6;
    }

    // The perception grid: the fog grid's cells, row by row from Origin.
    internal readonly struct C3PerceptionGrid
    {
        public readonly int Columns;
        public readonly int Rows;
        public readonly float CellSize;
        public readonly float2 Origin;

        public C3PerceptionGrid(int columns, int rows, float cellSize, float2 origin)
        {
            Columns = columns;
            Rows = rows;
            CellSize = cellSize;
            Origin = origin;
        }

        public int CellCount => Columns * Rows;
        public int PatchColumns => (Columns + C3PerceptionRules.PatchCells - 1) / C3PerceptionRules.PatchCells;

        // Positions outside the map clamp to its edge cells.
        public int CellOf(float2 position)
        {
            int2 cell = math.clamp((int2)math.floor((position - Origin) / CellSize), 0, new int2(Columns - 1, Rows - 1));
            return cell.y * Columns + cell.x;
        }

        public int2 Coordinates(int cell) => new(cell % Columns, cell / Columns);

        public float2 Centre(int cell) => Origin + ((float2)Coordinates(cell) + 0.5f) * CellSize;

        public C3CellRows RowsNear(C3Table<int> offsets, float2 point, float radius) =>
            offsets.Count == 0 ? default : new(offsets, Columns, Coordinates(CellOf(point - radius)), Coordinates(CellOf(point + radius)));

        public int PatchOf(int cell)
        {
            int2 at = Coordinates(cell) / C3PerceptionRules.PatchCells;
            return at.y * PatchColumns + at.x;
        }
    }

    // One contiguous run per grid row in the bounds of a circle.
    internal struct C3CellRows
    {
        private readonly C3Table<int> offsets;
        private readonly int columns;
        private readonly int left, right, bottom;
        private int z;

        internal C3CellRows(C3Table<int> offsets, int columns, int2 low, int2 high)
        {
            this.offsets = offsets;
            this.columns = columns;
            left = low.x;
            right = high.x + 1;
            bottom = high.y;
            z = low.y;
        }

        public bool Next(out int first, out int end)
        {
            first = end = 0;
            if (offsets.Count == 0 || z > bottom) return false;
            int row = z++ * columns;
            first = offsets[row + left];
            end = offsets[row + right];
            return true;
        }
    }

    [System.Flags]
    internal enum C3PerceivedFlags : byte
    {
        Armed = 1,
        Mobile = 2,
        Building = 4,
        // Can take a player's orders now: outside, not leaving a corridor.
        CanOrder = 8,
        Engaged = 16,
        // An unfinished site.
        Site = 32,
        Inside = 64,
        // Its type recruits squads.
        Recruits = 128
    }

    // What a perception build needs of a definition, by its blob index.
    internal struct C3PerceivedDefinition
    {
        // The definition's AI force, the number own and hostile strength add.
        public float Strength;
        public float Range;
        public float MinimumRange;
        // What its weapons deal a second to a target on land and on water.
        public float FireOnLand;
        public float FireOnWater;
        // By weapon kind, melee in x, ranged in y, artillery in z: each
        // kind's reach, the dead ground inside it, and its fire on land and
        // on water.
        public float3 KindRange;
        public float3 KindMinimumRange;
        public float3 KindFireOnLand;
        public float3 KindFireOnWater;
        // The kind of its longest reach.
        public C3BotWeaponKind Kind;
        // How many a ferry of it carries, before research.
        public int Capacity;
        public C3BotObjectClass Class;
        public C3ObjectMedium Medium;
        public C3PerceivedFlags Flags;

        public readonly bool Armed => (Flags & C3PerceivedFlags.Armed) != 0;
        public readonly bool Mobile => (Flags & C3PerceivedFlags.Mobile) != 0;
    }

    // One living owned entity of the world as a build reads it: the truth
    // tables, which no direct call reaches.
    internal struct C3PerceptionEntity
    {
        public ulong Id;
        // The fog groups that see it now.
        public ulong VisibleTeams;
        public ulong Target;
        public ulong Squad;
        public ulong Inside;
        public float X;
        public float Z;
        public float Facing;
        public float Reload;
        public float Progress;
        // Where its order leads: a gatherer's resource.
        public float OrderX;
        public float OrderZ;
        public int Definition;
        public int Health;
        public int MaximumHealth;
        public int Cell;
        public uint OrderRevision;
        public byte Slot;
        public byte Team;
        public C3PerceivedFlags Flags;
        public byte Order;
        public byte Activity;
        public sbyte Gathered;
        public byte Stance;
        public byte MineOccupants;
        public byte MineCapacity;
        public ushort Aboard;
        // A ferry's room, research counted.
        public ushort Room;
        public byte Moored;
        // A C3BotFerryState, None to Idle.
        public byte Ferry;
        public byte Commands;
        // How its last navigation goal ended (C3NavigationOutcome).
        public byte Outcome;
        // A wall piece's sprite, or a building's quarter turns.
        public byte Shape;
    }

    // A building or wall piece the team owns, sees or remembers, with what
    // placing beside it needs: its definition, owner and shape.
    internal struct C3KnownStructure
    {
        public float X;
        public float Z;
        public int Definition;
        public byte Owner;
        // A wall piece's sprite, or a building's quarter turns.
        public byte Shape;
    }

    // An unowned resource or deposit of the world.
    internal struct C3PerceptionResource
    {
        public ulong Id;
        public float X;
        public float Z;
        // What is left of a surface resource; 0 for a deposit.
        public int Amount;
        public int Cell;
        public C3ResourceKind Kind;
        public bool Deposit;
        // A surface resource that can be gathered, a deposit no mine holds.
        public bool Available;
    }
}
