// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Catalogs;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace C3Gameplay
{
    public enum C3ProductionKind : byte { Unit, Field }

    // Why a producer's queue does not advance: Resources for a repeat order
    // its owner cannot pay, Population for housing or the world's object
    // limit, QuantityLimit when every queued product is at its limit, Held
    // while the building researches or a port's water point is taken.
    public enum C3ProductionStall : byte { None, Resources, Population, QuantityLimit, Held }

    /// <summary>One product entry in a building's menu, as the original authors it.</summary>
    public sealed class C3ProductionOption
    {
        internal C3ProductionOption(
            C3NationUnitId producer,
            C3NationUnitId product,
            C3ProductionKind kind,
            int slot,
            int menuColumn,
            int menuRow,
            float durationSeconds,
            IReadOnlyList<C3ResourceCost> costs,
            string unitLockId,
            int unitLockCount)
        {
            Producer = producer;
            Product = product;
            Kind = kind;
            Slot = slot;
            MenuColumn = menuColumn;
            MenuRow = menuRow;
            DurationSeconds = durationSeconds;
            Costs = costs;
            UnitLockId = unitLockId;
            UnitLockCount = unitLockCount;
        }

        public C3NationUnitId Producer { get; }
        public C3NationUnitId Product { get; }
        public C3ProductionKind Kind { get; }
        // Slot retains the original's X + Y * 256 key. HUDSlot is the visible
        // eight-column by three-row projection; rows outside that projection
        // remain addressable in the catalog but are intentionally hidden.
        public int Slot { get; }
        public int MenuColumn { get; }
        public int MenuRow { get; }
        public int HudSlot => MenuColumn is >= 0 and < 8 &&
            MenuRow is >= 0 and < 3
            ? MenuColumn + MenuRow * 8
            : -1;
        public float DurationSeconds { get; }
        public IReadOnlyList<C3ResourceCost> Costs { get; }
        public string UnitLockId { get; }
        public int UnitLockCount { get; }
    }

    /// <summary>
    /// The original's production data belonging to one producer. Building exit
    /// points are world-axis offsets: the original's exit point lookup rotates
    /// only unit hosts, then production adds these values directly to the
    /// building pose. No points means the original's building-origin spawn
    /// fallback. A port has
    /// none: its ships appear at its water point
    /// (C3ConstructionPlacement.TryPortResourcePoint).
    /// </summary>
    public sealed class C3ProductionProducer
    {
        internal C3ProductionProducer(
            C3NationUnitId id,
            IReadOnlyList<C3ProductionOption> options,
            IReadOnlyList<float3> exitPoints,
            bool isPort,
            bool canSetRally)
        {
            Id = id;
            Options = options;
            ExitPoints = exitPoints;
            IsPort = isPort;
            CanSetRally = canSetRally;
        }

        public C3NationUnitId Id { get; }
        public IReadOnlyList<C3ProductionOption> Options { get; }
        public IReadOnlyList<float3> ExitPoints { get; }
        public bool IsPort { get; }
        public bool CanSetRally { get; }
    }

    /// <summary>Immutable production menus loaded for one world.</summary>
    public sealed class C3ProductionCatalog
    {
        private readonly Dictionary<C3NationUnitId,
            C3ProductionProducer> producers;

        internal C3ProductionCatalog(
            Dictionary<C3NationUnitId,
                C3ProductionProducer> sourceProducers)
        {
            producers = sourceProducers;
        }

        public bool TryGetMenu(
            C3NationUnitId producer,
            [NotNullWhen(true)] out IReadOnlyList<C3ProductionOption>? options)
        {
            if (producers.TryGetValue(producer, out C3ProductionProducer? value))
            {
                options = value.Options;
                return true;
            }

            options = null;
            return false;
        }

        public bool TryGetProducer(
            C3NationUnitId producer,
            [NotNullWhen(true)] out C3ProductionProducer? value) =>
            producers.TryGetValue(producer, out value);

        // Whether a building's menu offers the product as a field, sown
        // rather than trained.
        public bool IsField(C3NationUnitId product)
        {
            if (fields == null)
            {
                fields = new HashSet<C3NationUnitId>();
                foreach (C3ProductionProducer producer in producers.Values)
                    foreach (C3ProductionOption option in producer.Options)
                        if (option.Kind == C3ProductionKind.Field) fields.Add(option.Product);
            }
            return fields.Contains(product);
        }

        private HashSet<C3NationUnitId>? fields;
    }

    public struct C3ProductionOrder : IBufferElementData
    {
        public C3NationUnitIndex Product;
        // Positive is the finite amount still queued. -1 is the original's repeat.
        public int Amount;
        // Progress belongs to the item being produced, never to a parallel
        // producer component.
        public float ProgressSeconds;
        // Authored seconds advanced on the latest authority tick; zero while blocked.
        public float ProgressSecondsPerTick;
        // The original's refunds combine this admission-time own count with the
        // current base price and, for paired mercenaries, the current pair count.
        public int PriceCountSnapshot;
        // What each prepaid item cost, by C3ResourceKind: a rule a continued
        // match turned off refunds this, as the price may have changed with it.
        public FixedList32Bytes<int> PaidPrice;
        // Which spending statistic a refund takes back.
        public bool IsField;
        public uint PaidByPlayerSlot;
    }

    [C3ScriptComponent]
    public struct C3RallyPoint : IComponentData
    {
        public float2 Position;
    }

    // Mine and production exits finish the authored walk even if the host dies.
    // Commands and collision remain disabled until navigation completes.
    [C3ScriptComponent]
    public struct C3ExitCorridor : IComponentData
    {
        public uint GoalRevision;
    }

    // Production-only completion and rally data for the shared exit walk.
    [C3ScriptComponent]
    public struct C3ProductionExitCorridor : IComponentData
    {
        public byte HasRallyPoint;
        public float2 RallyPoint;
    }

    // A replica producer's queue head: the product being made now and its
    // progress, as of the replication frame Tick.
    public struct C3ProductionReplicaState : IComponentData
    {
        // The authority included production in its latest construction track.
        public bool QueueVisible;
        public C3NationUnitId Product;
        public float ProgressRatio;
        public C3ProductionStall Stall;
        public ulong Tick;
    }

    // A replica producer's queue by product, head first: a finite count,
    // repeat, or both.
    [InternalBufferCapacity(4)]
    public struct C3ProductionReplicaEntry : IBufferElementData
    {
        public C3NationUnitId Product;
        public int Count;
        // The amount of the product's last finite order, which a repeat
        // order converts.
        public int LastOrder;
        public bool Repeat;
    }

    public enum C3ProductionCommandKind : byte
    {
        Enqueue = 1,
        Cancel = 2,
        SetRallyPoint = 3,
        // Amount occupants leave the mine.
        ReleaseMineWorkers = 4,
        OpenGate = 5,
        CloseGate = 6,
        // Product passengers of a moored ferry go ashore; Amount -1 is all.
        Unload = 7,
        UnloadAll = 8
    }
}
