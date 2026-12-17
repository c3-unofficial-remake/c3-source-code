// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Catalogs;
using C3Gameplay;
using Unity.Entities;
using Unity.Mathematics;

namespace C3World
{
    public partial struct C3ReplicatedFieldGrowthState
    {
        public C3FieldVisualStage VisualStage;
        // The regrowths it used, which the editor's Inspector shows.
        public byte RegrowthsUsed;

        public readonly bool IsValid =>
            VisualStage is >= C3FieldVisualStage.Resting and
                <= C3FieldVisualStage.NearlyDepleted && RegrowthsUsed <= 1;

        partial void Unmarshalled()
        {
            if (!IsValid) throw new C3WireFormatException("The replicated field growth state is invalid.");
        }
    }

    public partial struct C3ReplicatedSurfaceResourceState
    {
        public C3ResourceKind Kind;
        public int HitPoints;
        public byte Available;
        public byte StumpVariant;

        public readonly bool IsValid =>
            (Kind is C3ResourceKind.Food or C3ResourceKind.Wood or
                C3ResourceKind.Stone) &&
            (HitPoints >= 0 || Kind == C3ResourceKind.Food && HitPoints >= -100 ||
             Kind == C3ResourceKind.Wood && StumpVariant != 0) &&
            Available <= 1 &&
            StumpVariant <= 4 &&
            (StumpVariant == 0 ||
             Kind == C3ResourceKind.Wood && Available == 1 &&
             HitPoints <= 0);

        partial void Unmarshalled()
        {
            if (!IsValid) throw new C3WireFormatException("The replicated surface resource state is invalid.");
        }
    }

    // One product of a production queue: its finite count, repeat, or
    // both when a repeat follows a finite order a different price kept apart.
    public struct C3ReplicatedProductionEntry
    {
        // The product's catalog index (C3CatalogWire), not its SIDs.
        public C3NationUnitIndex Product;
        [C3Wire(C3WireEncoding.Var)]
        public int Count;
        // The amount of the product's last finite order: the one a repeat
        // order converts (C3ProductionSystem.Enqueue).
        [C3Wire(C3WireEncoding.Var)]
        public int LastOrder;
        public byte Repeat;
    }

    public enum C3ReplicatedProductionMode : byte
    {
        // No production information or inspection grant.
        None,
        // The queue is as last sent; only the head's progress moved.
        Progress,
        // The whole queue (possibly empty), after a change or for a new receiver.
        Queue
    }

    public partial struct C3ReplicatedConstructionState
    {
        // The original's production menu holds at most this many products.
        public const int MaximumProductionEntries = 64;

        public float Progress;
        public float DurationSeconds;
        public int CurrentHitPoints;
        public int MaximumHitPoints;
        public ulong BoundDepositEntityId;
        public byte VisualStage;
        public byte ActiveBuilderCount;
        public byte MineOccupantCount;
        // Workers walking in to a reserved place.
        public byte MineReservedCount;
        public byte MineCapacity;
        public C3ConstructionStatus Status;
        public C3LifeKind LifeKind;
        public ulong DeathTick;
        public ulong DespawnTick;
        public C3ReplicatedProductionMode ProductionMode;
        [C3WireGroup(nameof(ProductionMode))]
        [C3WireGroup(nameof(MineCapacity))]
        [C3WireRows(byte.MaxValue)]
        public C3MineOccupantType[]? MineOccupantTypes;
        // In Queue mode, the queue by product in order of first appearance:
        // the first is the one being made, at ProductionProgressRatio.
        [C3WireRows(MaximumProductionEntries)]
        [C3WireGroup(nameof(ProductionMode), C3WireWhen.Equal, (ulong)C3ReplicatedProductionMode.Queue)]
        public C3ReplicatedProductionEntry[]? ProductionQueue;
        [C3WireGroup(nameof(ProductionMode))]
        public float ProductionProgressRatio;
        [C3WireGroup(nameof(ProductionMode))]
        public C3ProductionStall ProductionStall;
        public byte HasRallyPoint;
        [C3WireGroup(nameof(HasRallyPoint))]
        public float2 RallyPoint;
        // 0 for anything but a gate, then 1 closed and 2 open.
        public byte Gate;
        // An editor turn's quarters (C3BuildingTurn).
        public byte Turn;
        // The ship a port is building, seen by everyone who sees the port as
        // the original's dummy, and its stage 0-3.
        public C3NationUnitIndex ShipProduct;
        [C3WireGroup("ShipProduct.Value")]
        public byte ShipStage;
        // Progress, CurrentHitPoints and ProductionProgressRatio as of
        // SampleTick, changing by these per tick: a replica extrapolates them
        // between records. A record carries the rates that are not zero.
        [C3WireGroup("Curves")]
        public ulong SampleTick;
        [C3WireGroup("Curves", 1)]
        public float ProgressRate;
        [C3WireGroup("Curves", 2)]
        public float ProductionRate;
        [C3WireGroup("Curves", 4)]
        public float HitPointRate;

        // Everything a replica shows but the extrapolated values. The builder
        // count changes with every construct cycle and shows nothing.
        public readonly bool SameDiscreteState(in C3ReplicatedConstructionState other) =>
            DurationSeconds == other.DurationSeconds &&
            MaximumHitPoints == other.MaximumHitPoints &&
            BoundDepositEntityId == other.BoundDepositEntityId &&
            VisualStage == other.VisualStage &&
            MineOccupantCount == other.MineOccupantCount &&
            MineReservedCount == other.MineReservedCount &&
            MineCapacity == other.MineCapacity &&
            SameMineOccupantTypes(other) &&
            Status == other.Status &&
            LifeKind == other.LifeKind &&
            DeathTick == other.DeathTick &&
            DespawnTick == other.DespawnTick &&
            (ProductionMode == C3ReplicatedProductionMode.None) ==
                (other.ProductionMode == C3ReplicatedProductionMode.None) &&
            ProductionStall == other.ProductionStall &&
            HasRallyPoint == other.HasRallyPoint &&
            math.all(RallyPoint == other.RallyPoint) &&
            Gate == other.Gate &&
            Turn == other.Turn &&
            ShipProduct.Value == other.ShipProduct.Value &&
            ShipStage == other.ShipStage;

        private readonly bool SameMineOccupantTypes(in C3ReplicatedConstructionState other)
        {
            ReadOnlySpan<C3MineOccupantType> left = MineOccupantTypes;
            ReadOnlySpan<C3MineOccupantType> right = other.MineOccupantTypes;
            if (left.Length != right.Length) return false;
            for (int index = 0; index < left.Length; index++)
                if (left[index].Definition.Value != right[index].Definition.Value ||
                    left[index].Count != right[index].Count) return false;
            return true;
        }

        partial void Unmarshalled()
        {
            int occupants = 0;
            uint previousDefinition = 0;
            foreach (C3MineOccupantType entry in MineOccupantTypes!)
            {
                if (!entry.Definition.IsResolved || entry.Definition.Value <= previousDefinition || entry.Count == 0)
                    throw new C3WireFormatException("The replicated mine occupant type is invalid.");
                previousDefinition = entry.Definition.Value;
                occupants += entry.Count;
            }
            if (ProductionMode != C3ReplicatedProductionMode.None && MineCapacity != 0 && occupants != MineOccupantCount)
                throw new C3WireFormatException("The replicated mine occupant counts do not match occupancy.");

            foreach (C3ReplicatedProductionEntry entry in ProductionQueue!)
            {
                if (!entry.Product.IsResolved || entry.Repeat > 1 || entry.Count == 0 && entry.Repeat == 0 ||
                    entry.LastOrder > entry.Count)
                    throw new C3WireFormatException("The replicated production entry is invalid.");
            }

            if (HasRallyPoint > 1 || Gate > 2 || Turn > 3 || ShipStage > 3 ||
                !float.IsFinite(Progress) || Progress < 0f || Progress > 1f ||
                !float.IsFinite(DurationSeconds) || DurationSeconds <= 0f || CurrentHitPoints < 0 ||
                MaximumHitPoints <= 0 || VisualStage > 3 || ActiveBuilderCount > 30 ||
                MineOccupantCount > MineCapacity || CurrentHitPoints > MaximumHitPoints ||
                Status == C3ConstructionStatus.Complete && (Progress < 1f || VisualStage != 3) ||
                !float.IsFinite(ProductionProgressRatio) || ProductionProgressRatio < 0f ||
                ProductionProgressRatio > 1f || HasRallyPoint != 0 && !math.all(math.isfinite(RallyPoint)) ||
                !float.IsFinite(ProgressRate) || ProgressRate < 0f || !float.IsFinite(ProductionRate) ||
                ProductionRate < 0f || !float.IsFinite(HitPointRate))
                throw new C3WireFormatException("The replicated construction state is invalid.");
        }
    }

    public readonly struct C3TrackRevision : IEquatable<C3TrackRevision>
    {
        public C3TrackRevision(uint value)
        {
            if (value == 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value));
            }

            Value = value;
        }

        public uint Value { get; }
        public bool IsValid => Value != 0;

        public C3TrackRevision Next()
        {
            if (Value == uint.MaxValue)
            {
                throw new InvalidOperationException(
                    "The temporal track revision space is exhausted.");
            }

            return new C3TrackRevision(Value + 1);
        }

        public bool Equals(C3TrackRevision other) => Value == other.Value;
        public override bool Equals(object obj) =>
            obj is C3TrackRevision other && Equals(other);
        public override int GetHashCode() => (int)Value;
    }

    public partial struct C3ReplicatedOwnershipState : IComponentData
    {
        public C3TrackRevision Revision;
        public uint OwnerSlot;

        partial void Unmarshalled()
        {
            if (!Revision.IsValid || OwnerSlot == 0)
                throw new C3WireFormatException("The replicated ownership state is invalid.");
        }
    }

    [C3ScriptComponent(Client = true)]
    public partial struct C3ReplicatedUnitActivityStep : IComponentData
    {
        public C3TrackRevision Revision;
        public ulong EffectiveTick;
        public C3UnitActivityKind Kind;
        public uint OrderRevision;
        public byte ProductionExitCompleted;
        public C3ResourceKind GatheringResourceKind;
        public byte IsGathering;
        // The mine or ferry an Interior unit is in, or the moored ferry whose
        // ladder a unit walks. Only its own team ever receives an interior
        // unit.
        public ulong HostEntityId;
        // The ferry a unit holds a place on, from its board order until it is
        // aboard: its owner's ferry counts it as coming.
        public ulong BoardingEntityId;
        // A ferry with its ladder down: units board and land.
        [C3WireGroup("Ladder", 1), C3Wire(C3WireEncoding.Packed)]
        public byte Moored;
        // A ferry opening its ladder or moored: the ladder plays its open
        // clip from the landing on.
        [C3WireGroup("Ladder", 2), C3Wire(C3WireEncoding.Packed)]
        public byte LadderOpen;
        // Where an open ladder meets the shore; its owner sees the rally
        // marker there.
        [C3WireGroup("Ladder", 2)]
        public float2 LandingPoint;
        // An Interior passenger queued to go ashore; a bit of the same mask.
        [C3WireGroup("Ladder", 4), C3Wire(C3WireEncoding.Packed)]
        public byte Leaving;
        // A patrolling unit's current leg (origin -> destination); redacted for
        // non-owner playing peers.
        [C3WireGroup("Ladder", 8), C3Wire(C3WireEncoding.Packed)]
        public byte Patrolling;
        [C3WireGroup("Ladder", 8)]
        public float2 PatrolOrigin;
        [C3WireGroup("Ladder", 8)]
        public float2 PatrolDestination;

        public readonly bool IsValid =>
            Revision.IsValid &&
            C3Enums.IsDefined((C3UnitActivityKind)Kind) &&
            IsGathering <= 1 &&
            (IsGathering == 0 || C3Enums.IsDefined((C3ResourceKind)GatheringResourceKind)) &&
            Patrolling <= 1 &&
            (Patrolling == 0 || math.all(math.isfinite(PatrolOrigin)) && math.all(math.isfinite(PatrolDestination)));

        // A step that tells a replica nothing new: it differs only in its
        // revision and tick.
        public readonly bool SameState(in C3ReplicatedUnitActivityStep other) =>
            Kind == other.Kind &&
            OrderRevision == other.OrderRevision &&
            ProductionExitCompleted == other.ProductionExitCompleted &&
            GatheringResourceKind == other.GatheringResourceKind &&
            IsGathering == other.IsGathering &&
            HostEntityId == other.HostEntityId &&
            BoardingEntityId == other.BoardingEntityId &&
            Moored == other.Moored &&
            LadderOpen == other.LadderOpen &&
            Leaving == other.Leaving &&
            math.all(LandingPoint == other.LandingPoint) &&
            Patrolling == other.Patrolling &&
            math.all(PatrolOrigin == other.PatrolOrigin) &&
            math.all(PatrolDestination == other.PatrolDestination);

        partial void Unmarshalled()
        {
            if (!IsValid || ProductionExitCompleted > 1 || Moored > LadderOpen)
                throw new C3WireFormatException("The replicated unit activity is invalid.");
        }
    }

    public partial struct C3ReplicatedUnitCargoStep : IComponentData
    {
        public C3TrackRevision Revision;
        public ulong EffectiveTick;
        public C3ResourceKind Kind;
        [C3Wire(C3WireEncoding.Var)]
        public int Hits;

        public readonly bool IsValid =>
            Revision.IsValid &&
            Hits >= 0 &&
            (Hits == 0 || Kind is C3ResourceKind.Food or C3ResourceKind.Wood or
                C3ResourceKind.Stone);

        partial void Unmarshalled()
        {
            if (!IsValid) throw new C3WireFormatException("The replicated unit cargo is invalid.");
        }
    }

    /// <summary>
    /// The complete durable combat state for one replica entity. Keeping this
    /// together makes a snapshot self-sufficient when a client joins during a
    /// wind-up, cooldown, or corpse lifetime.
    /// </summary>
    // The groups of C3ReplicatedCombatState a record carries.
    [Flags]
    public enum C3CombatFields : uint
    {
        OrderRevision = 1 << 0,
        // Phase, release state and weapon slot.
        Phase = 1 << 1,
        // Start, release and end ticks and prepare advances.
        Timing = 1 << 2,
        Target = 1 << 3,
        Cooldown = 1 << 4,
        Health = 1 << 5,
        // The ready stance and the unprepare that leaves it.
        Ready = 1 << 6,
        // Guarding and the combat policy.
        Stance = 1 << 7,
        Life = 1 << 8,
        // The squad slot's position and facing and the group's pose.
        SquadPlace = 1 << 9,
        // The rest of the squad.
        Squad = 1 << 10,
        Kills = 1 << 11,
        // A fishing boat's catch.
        Fish = 1 << 12,
        // The hold's curve: it changes only when the hold starts, pauses,
        // resumes, breaks or completes.
        SquadHold = 1 << 13,
        All = (1 << 14) - 1
    }

    // A record carries the groups set in its C3CombatFields, after the
    // revision: a spawn and a catch-up all, a change those that changed.
    public partial struct C3ReplicatedCombatState : IComponentData
    {
        public C3TrackRevision Revision;
        [C3WireGroup(typeof(C3CombatFields), (ulong)C3CombatFields.OrderRevision)]
        public uint OrderRevision;
        [C3WireGroup(typeof(C3CombatFields), (ulong)C3CombatFields.Phase)]
        public C3CombatPhase Phase;
        [C3WireGroup(typeof(C3CombatFields), (ulong)C3CombatFields.Phase)]
        public C3CombatReleaseState ReleaseState;
        [C3WireGroup(typeof(C3CombatFields), (ulong)C3CombatFields.Phase)]
        public byte WeaponSlot;
        [C3WireGroup(typeof(C3CombatFields), (ulong)C3CombatFields.Timing)]
        public ulong StartTick;
        [C3WireGroup(typeof(C3CombatFields), (ulong)C3CombatFields.Timing)]
        [C3WireDelta(nameof(StartTick), ZeroIsNone = true)]
        public ulong ReleaseTick;
        [C3WireGroup(typeof(C3CombatFields), (ulong)C3CombatFields.Timing)]
        [C3WireDelta(nameof(StartTick), ZeroIsNone = true)]
        public ulong EndTick;
        // ACL frames of the entry transition played before the release.
        [C3WireGroup(typeof(C3CombatFields), (ulong)C3CombatFields.Timing), C3Wire(C3WireEncoding.Var)]
        public int PrepareAdvances;
        [C3WireGroup(typeof(C3CombatFields), (ulong)C3CombatFields.Timing)]
        [C3WireGroup("Transition", 7), C3Wire(C3WireEncoding.Packed)]
        public byte PrepareFromSlot;
        [C3WireGroup(typeof(C3CombatFields), (ulong)C3CombatFields.Timing), C3WireGroup("Transition", 8)]
        public ulong ChargeStartTick;
        [C3WireGroup(typeof(C3CombatFields), (ulong)C3CombatFields.Timing), C3WireGroup("Transition", 8)]
        [C3WireDelta(nameof(ChargeStartTick))]
        public ulong ChargeReadyTick;
        [C3WireGroup(typeof(C3CombatFields), (ulong)C3CombatFields.Target)]
        public ulong TargetEntityId;
        [C3WireGroup(typeof(C3CombatFields), (ulong)C3CombatFields.Target)]
        public bool IsPointAttack;
        [C3WireGroup(typeof(C3CombatFields), (ulong)C3CombatFields.Target), C3WireGroup(nameof(IsPointAttack))]
        public float2 TargetPoint;
        [C3WireGroup(typeof(C3CombatFields), (ulong)C3CombatFields.Kills), C3Wire(C3WireEncoding.Var)]
        public int Kills;
        [C3WireGroup(typeof(C3CombatFields), (ulong)C3CombatFields.Fish), C3Wire(C3WireEncoding.Var)]
        public int Fish;
        [C3WireGroup(typeof(C3CombatFields), (ulong)C3CombatFields.Cooldown)]
        public ulong CooldownReadyTick;
        [C3WireGroup(typeof(C3CombatFields), (ulong)C3CombatFields.Cooldown)]
        public ulong CooldownReleaseTick;
        [C3WireGroup(typeof(C3CombatFields), (ulong)C3CombatFields.Health), C3Wire(C3WireEncoding.ZigZag)]
        public int CurrentHitPoints;
        [C3WireGroup(typeof(C3CombatFields), (ulong)C3CombatFields.Health), C3Wire(C3WireEncoding.ZigZag)]
        public int MaximumHitPoints;
        [C3WireGroup(typeof(C3CombatFields), (ulong)C3CombatFields.Health), C3Wire(C3WireEncoding.ZigZag)]
        public int CurrentShield;
        // The ready stance (C3CombatRuntime.ReadySlot).
        [C3WireGroup(typeof(C3CombatFields), (ulong)C3CombatFields.Ready)]
        public byte ReadySlot;
        // C3CombatRuntime.UnprepareSlot/StartTick/EndTick.
        [C3WireGroup(typeof(C3CombatFields), (ulong)C3CombatFields.Ready)]
        public byte UnprepareSlot;
        [C3WireGroup(typeof(C3CombatFields), (ulong)C3CombatFields.Ready), C3WireGroup(nameof(UnprepareSlot))]
        public ulong UnprepareStartTick;
        [C3WireGroup(typeof(C3CombatFields), (ulong)C3CombatFields.Ready), C3WireGroup(nameof(UnprepareSlot))]
        [C3WireDelta(nameof(UnprepareStartTick))]
        public ulong UnprepareEndTick;
        [C3WireGroup(typeof(C3CombatFields), (ulong)C3CombatFields.Stance)]
        public bool Guarding;
        [C3WireGroup(typeof(C3CombatFields), (ulong)C3CombatFields.Stance)]
        public C3CombatPolicyFlags CombatPolicy;
        [C3WireGroup(typeof(C3CombatFields), (ulong)C3CombatFields.Life)]
        public C3LifeKind LifeKind;
        [C3WireGroup(typeof(C3CombatFields), (ulong)C3CombatFields.Life)]
        public ulong DeathTick;
        [C3WireGroup(typeof(C3CombatFields), (ulong)C3CombatFields.Life)]
        public ulong DespawnTick;
        [C3WireGroup(typeof(C3CombatFields), (ulong)C3CombatFields.Life)]
        public uint CorpseSeed;
        [C3WireGroup(typeof(C3CombatFields), (ulong)C3CombatFields.Life)]
        public byte DeathWeapon;
        [C3WireGroup(typeof(C3CombatFields), (ulong)C3CombatFields.SquadPlace,
            Members = new[] { nameof(C3SquadRuntime.SlotPosition), nameof(C3SquadRuntime.Facing),
                nameof(C3SquadRuntime.GroupCenter), nameof(C3SquadRuntime.GroupFacing),
                nameof(C3SquadRuntime.GroupFrontRow) })]
        [C3WireGroup(typeof(C3CombatFields), (ulong)C3CombatFields.SquadHold,
            Members = new[] { nameof(C3SquadRuntime.HoldAnchorTick), nameof(C3SquadRuntime.HoldAccrued),
                nameof(C3SquadRuntime.HoldTicks) })]
        [C3Wire(C3WireEncoding.Var,
            Members = new[] { nameof(C3SquadRuntime.HoldAccrued), nameof(C3SquadRuntime.HoldTicks) })]
        [C3WireGroup(typeof(C3CombatFields), (ulong)C3CombatFields.Squad,
            Members = new[] { nameof(C3SquadRuntime.SquadId), nameof(C3SquadRuntime.FormationDefinitionId),
                nameof(C3SquadRuntime.SlotIndex), nameof(C3SquadRuntime.ShieldBonus),
                nameof(C3SquadRuntime.DamageBonus), nameof(C3SquadRuntime.RosterIndex),
                nameof(C3SquadRuntime.GridWidth), nameof(C3SquadRuntime.GridHeight) })]
        [C3WireGroup(nameof(C3SquadRuntime.SquadId),
            Members = new[] { nameof(C3SquadRuntime.FormationDefinitionId), nameof(C3SquadRuntime.SlotIndex),
                nameof(C3SquadRuntime.ShieldBonus), nameof(C3SquadRuntime.DamageBonus),
                nameof(C3SquadRuntime.RosterIndex), nameof(C3SquadRuntime.GridWidth),
                nameof(C3SquadRuntime.GridHeight) })]
        [C3Wire(C3WireEncoding.ZigZag,
            Members = new[] { nameof(C3SquadRuntime.FormationDefinitionId), nameof(C3SquadRuntime.SlotIndex),
                nameof(C3SquadRuntime.ShieldBonus), nameof(C3SquadRuntime.DamageBonus),
                nameof(C3SquadRuntime.RosterIndex), nameof(C3SquadRuntime.GridWidth),
                nameof(C3SquadRuntime.GridHeight) })]
        [C3Wire(C3WireEncoding.None, Members = new[] { nameof(C3SquadRuntime.OwnerSlot) })]
        public C3SquadRuntime Squad;

        public readonly bool IsValid =>
            Revision.IsValid &&
            CurrentHitPoints >= 0 &&
            MaximumHitPoints > 0 &&
            CurrentHitPoints <= MaximumHitPoints &&
            CurrentShield >= 0 &&
            Kills >= 0 &&
            Fish >= 0 &&
            (Squad.SquadId == 0 ? Squad.FormationDefinitionId == 0 : (Squad.FormationDefinitionId > 0 || Squad.FormationDefinitionId == -1)) &&
            Squad.SlotIndex >= 0 &&
            Squad.HoldAccrued <= Squad.HoldTicks &&
            math.all(math.isfinite(Squad.SlotPosition)) &&
            math.all(math.isfinite(Squad.Facing)) &&
            math.all(math.isfinite(Squad.GroupCenter)) && math.all(math.isfinite(Squad.GroupFacing)) &&
            math.isfinite(Squad.GroupFrontRow) &&
            C3Enums.IsDefined((C3LifeKind)LifeKind) &&
            C3Enums.IsDefined((C3CombatPhase)Phase) &&
            C3Enums.IsDefined((C3CombatReleaseState)ReleaseState) &&
            HasValidReleaseTiming() &&
            CooldownReadyTick >= CooldownReleaseTick &&
            PrepareFromSlot <= 4 && ChargeReadyTick >= ChargeStartTick &&
            UnprepareEndTick >= UnprepareStartTick &&
            (LifeKind != C3LifeKind.Alive ||
                (DeathTick == 0 && DespawnTick == 0)) &&
            (!IsPointAttack ||
                (TargetEntityId == 0 && math.all(math.isfinite(TargetPoint))));

        private readonly bool HasValidReleaseTiming() => ReleaseState switch
        {
            C3CombatReleaseState.None =>
                Phase != C3CombatPhase.WindingUp &&
                StartTick == 0 &&
                ReleaseTick == 0 &&
                (Phase == C3CombatPhase.Recovering || EndTick == 0),
            C3CombatReleaseState.Pending =>
                Phase == C3CombatPhase.WindingUp &&
                ReleaseTick == 0 &&
                EndTick == 0,
            C3CombatReleaseState.Released =>
                Phase == C3CombatPhase.Recovering &&
                ReleaseTick >= StartTick &&
                EndTick >= ReleaseTick,
            C3CombatReleaseState.Failed =>
                Phase == C3CombatPhase.Recovering &&
                ReleaseTick == 0 &&
                EndTick >= StartTick,
            _ => false
        };

        // A full record is validated here, a partial one after its merge.
        partial void Unmarshalled(C3CombatFields fields)
        {
            if (!Revision.IsValid || PrepareFromSlot > 4 || fields == C3CombatFields.All && !IsValid)
                throw new C3WireFormatException("The replicated combat state is invalid.");
        }

        // The groups of change over baseline.
        public static C3ReplicatedCombatState Merge(
            in C3ReplicatedCombatState baseline,
            in C3ReplicatedCombatState change,
            C3CombatFields fields)
        {
            C3ReplicatedCombatState value = baseline;
            value.Revision = change.Revision;
            if ((fields & C3CombatFields.OrderRevision) != 0) value.OrderRevision = change.OrderRevision;
            if ((fields & C3CombatFields.Phase) != 0)
            {
                value.Phase = change.Phase;
                value.ReleaseState = change.ReleaseState;
                value.WeaponSlot = change.WeaponSlot;
            }

            if ((fields & C3CombatFields.Timing) != 0)
            {
                value.StartTick = change.StartTick;
                value.ReleaseTick = change.ReleaseTick;
                value.EndTick = change.EndTick;
                value.PrepareAdvances = change.PrepareAdvances;
                value.PrepareFromSlot = change.PrepareFromSlot;
                value.ChargeStartTick = change.ChargeStartTick;
                value.ChargeReadyTick = change.ChargeReadyTick;
            }

            if ((fields & C3CombatFields.Target) != 0)
            {
                value.TargetEntityId = change.TargetEntityId;
                value.IsPointAttack = change.IsPointAttack;
                value.TargetPoint = change.TargetPoint;
            }

            if ((fields & C3CombatFields.Kills) != 0) value.Kills = change.Kills;
            if ((fields & C3CombatFields.Fish) != 0) value.Fish = change.Fish;
            if ((fields & C3CombatFields.Cooldown) != 0)
            {
                value.CooldownReadyTick = change.CooldownReadyTick;
                value.CooldownReleaseTick = change.CooldownReleaseTick;
            }
            if ((fields & C3CombatFields.Health) != 0)
            {
                value.CurrentHitPoints = change.CurrentHitPoints;
                value.MaximumHitPoints = change.MaximumHitPoints;
                value.CurrentShield = change.CurrentShield;
            }

            if ((fields & C3CombatFields.Ready) != 0)
            {
                value.ReadySlot = change.ReadySlot;
                value.UnprepareSlot = change.UnprepareSlot;
                value.UnprepareStartTick = change.UnprepareStartTick;
                value.UnprepareEndTick = change.UnprepareEndTick;
            }

            if ((fields & C3CombatFields.Stance) != 0)
            {
                value.Guarding = change.Guarding;
                value.CombatPolicy = change.CombatPolicy;
            }

            if ((fields & C3CombatFields.Life) != 0)
            {
                value.LifeKind = change.LifeKind;
                value.DeathTick = change.DeathTick;
                value.DespawnTick = change.DespawnTick;
                value.CorpseSeed = change.CorpseSeed;
                value.DeathWeapon = change.DeathWeapon;
            }

            if ((fields & C3CombatFields.SquadPlace) != 0)
            {
                value.Squad.SlotPosition = change.Squad.SlotPosition;
                value.Squad.Facing = change.Squad.Facing;
                value.Squad.GroupCenter = change.Squad.GroupCenter;
                value.Squad.GroupFacing = change.Squad.GroupFacing;
                value.Squad.GroupFrontRow = change.Squad.GroupFrontRow;
            }

            if ((fields & C3CombatFields.SquadHold) != 0)
            {
                value.Squad.HoldAnchorTick = change.Squad.HoldAnchorTick;
                value.Squad.HoldAccrued = change.Squad.HoldAccrued;
                value.Squad.HoldTicks = change.Squad.HoldTicks;
            }

            if ((fields & C3CombatFields.Squad) != 0)
            {
                value.Squad.SquadId = change.Squad.SquadId;
                value.Squad.FormationDefinitionId = change.Squad.FormationDefinitionId;
                value.Squad.SlotIndex = change.Squad.SlotIndex;
                value.Squad.ShieldBonus = change.Squad.ShieldBonus;
                value.Squad.DamageBonus = change.Squad.DamageBonus;
                value.Squad.RosterIndex = change.Squad.RosterIndex;
                value.Squad.GridWidth = change.Squad.GridWidth;
                value.Squad.GridHeight = change.Squad.GridHeight;
            }

            return value;
        }

        // The groups a record must carry to turn previous into this state.
        // A set target always goes: each connection hides the targets it
        // does not hold, so the field is not the same on every connection.
        public readonly C3CombatFields ChangedSince(in C3ReplicatedCombatState previous)
        {
            C3CombatFields fields = default;
            if (Kills != previous.Kills) fields |= C3CombatFields.Kills;
            if (Fish != previous.Fish) fields |= C3CombatFields.Fish;
            if (OrderRevision != previous.OrderRevision) fields |= C3CombatFields.OrderRevision;
            if (Phase != previous.Phase || ReleaseState != previous.ReleaseState ||
                WeaponSlot != previous.WeaponSlot) fields |= C3CombatFields.Phase;
            if (StartTick != previous.StartTick || ReleaseTick != previous.ReleaseTick ||
                EndTick != previous.EndTick || PrepareAdvances != previous.PrepareAdvances ||
                PrepareFromSlot != previous.PrepareFromSlot || ChargeStartTick != previous.ChargeStartTick ||
                ChargeReadyTick != previous.ChargeReadyTick)
                fields |= C3CombatFields.Timing;
            if (CooldownReadyTick != previous.CooldownReadyTick || CooldownReleaseTick != previous.CooldownReleaseTick)
                fields |= C3CombatFields.Cooldown;
            if (CurrentHitPoints != previous.CurrentHitPoints || MaximumHitPoints != previous.MaximumHitPoints ||
                CurrentShield != previous.CurrentShield) fields |= C3CombatFields.Health;
            if (ReadySlot != previous.ReadySlot ||
                UnprepareSlot != previous.UnprepareSlot || UnprepareStartTick != previous.UnprepareStartTick ||
                UnprepareEndTick != previous.UnprepareEndTick)
                fields |= C3CombatFields.Ready;
            if (Guarding != previous.Guarding || CombatPolicy != previous.CombatPolicy)
                fields |= C3CombatFields.Stance;
            if (LifeKind != previous.LifeKind || DeathTick != previous.DeathTick ||
                DespawnTick != previous.DespawnTick || CorpseSeed != previous.CorpseSeed ||
                DeathWeapon != previous.DeathWeapon)
                fields |= C3CombatFields.Life;
            if (math.any(Squad.SlotPosition != previous.Squad.SlotPosition) ||
                math.any(Squad.Facing != previous.Squad.Facing) ||
                math.any(Squad.GroupCenter != previous.Squad.GroupCenter) ||
                math.any(Squad.GroupFacing != previous.Squad.GroupFacing) ||
                Squad.GroupFrontRow != previous.Squad.GroupFrontRow) fields |= C3CombatFields.SquadPlace;
            if (Squad.HoldAnchorTick != previous.Squad.HoldAnchorTick || Squad.HoldAccrued != previous.Squad.HoldAccrued ||
                Squad.HoldTicks != previous.Squad.HoldTicks) fields |= C3CombatFields.SquadHold;
            if (Squad.SquadId != previous.Squad.SquadId ||
                Squad.FormationDefinitionId != previous.Squad.FormationDefinitionId ||
                Squad.SlotIndex != previous.Squad.SlotIndex || Squad.ShieldBonus != previous.Squad.ShieldBonus ||
                Squad.DamageBonus != previous.Squad.DamageBonus || Squad.RosterIndex != previous.Squad.RosterIndex ||
                Squad.GridWidth != previous.Squad.GridWidth || Squad.GridHeight != previous.Squad.GridHeight)
                fields |= C3CombatFields.Squad;
            // Refresh per-peer target redaction on public changes, but a kill-only
            // update must not manufacture a target delta for every observer.
            if (TargetEntityId != previous.TargetEntityId || IsPointAttack != previous.IsPointAttack ||
                math.any(TargetPoint != previous.TargetPoint) ||
                (fields & ~C3CombatFields.Kills) != 0 &&
                (TargetEntityId != 0 || IsPointAttack || previous.TargetEntityId != 0 || previous.IsPointAttack))
                fields |= C3CombatFields.Target;
            return fields;
        }
    }

    // A projectile's flight from Tick: a replica flies it from Position with
    // C3ProjectileFlight until the next state or its despawn.
    public partial struct C3ReplicatedProjectileState : IComponentData
    {
        public C3TrackRevision Revision;
        public ulong Tick;
        public float3 Position;
        [C3Wire(C3WireEncoding.Var, Members = new[] { nameof(C3ReplicatedProjectileFlight.Node) })]
        public C3ReplicatedProjectileFlight Value;

        public readonly bool IsValid =>
            Revision.IsValid &&
            math.all(math.isfinite(Position)) &&
            Value.Node >= 0 &&
            Value.SourceEntityId != 0 &&
            math.all(math.isfinite(Value.Velocity)) &&
            float.IsFinite(Value.Gravity) &&
            float.IsFinite(Value.ProgressRemainder) &&
            Value.ProgressRemainder >= 0f &&
            Value.ProgressRemainder < C3AuthoredTime
                .SecondsPerAuthoredFrame + 0.000001f &&
            Value.Landed <= 1;

        partial void Unmarshalled()
        {
            if (!IsValid) throw new C3WireFormatException("The replicated projectile state is invalid.");
        }
    }

    // What a replica draws and flies a projectile by; the rest of its
    // C3ProjectileState is the authority's alone.
    public struct C3ReplicatedProjectileFlight
    {
        // Index into the catalog blob's Projectiles: the original's node flying.
        public int Node;
        public byte WeaponSlot;
        public ulong SourceEntityId;
        // The shooter's definition: a replica draws the shell without
        // holding its shooter.
        public C3NationUnitIndex OwnerDefinition;
        public float3 Velocity;
        public float Gravity;
        public float ProgressRemainder;
        public byte Landed;

        public static C3ReplicatedProjectileFlight Of(in C3ProjectileState state) => new()
        {
            Node = state.Node, WeaponSlot = state.WeaponSlot, SourceEntityId = state.SourceEntityId,
            OwnerDefinition = state.OwnerDefinition, Velocity = state.Velocity, Gravity = state.Gravity, ProgressRemainder = state.ProgressRemainder,
            Landed = state.Landed
        };

        public readonly C3ProjectileState State => new()
        {
            Node = Node, WeaponSlot = WeaponSlot, SourceEntityId = SourceEntityId, OwnerDefinition = OwnerDefinition,
            Velocity = Velocity,
            Gravity = Gravity, ProgressRemainder = ProgressRemainder, Landed = Landed
        };
    }

    // A replica projectile's flight evaluated at Tick and Tick + 1 from its
    // replicated state at KeyTick.
    public struct C3ProjectileFlightSample : IComponentData
    {
        public ulong KeyTick;
        public ulong Tick;
        public float3 Position;
        public float3 Velocity;
        public float Remainder;
        public float3 NextPosition;
        public float3 NextVelocity;
        public float NextRemainder;
        public bool Valid;
    }

    public struct C3ReplicaProjectile : IComponentData
    {
    }

    [InternalBufferCapacity(4)]
    public struct C3UnitActivityHistoryElement : IBufferElementData
    {
        public C3ReplicatedUnitActivityStep Value;
    }

    // A port building a ship: its product and stage 0-3.
    [C3ScriptComponent(Server = false, Client = true)]
    public struct C3ShipUnderConstruction : IComponentData
    {
        public C3NationUnitIndex Product;
        public byte Stage;
    }

    public struct C3NetworkPose : IComponentData
    {
        public float3 Position;
        public quaternion Rotation;
    }

    public struct C3ActivitySamplingActive :
        IComponentData,
        IEnableableComponent
    {
    }

    // What a replica keeps of its last combat record: the revision that
    // orders records, and the private and selection fields read off it.
    [C3ScriptComponent(Server = false, Client = true)]
    public struct C3ReplicaCombat : IComponentData
    {
        public C3TrackRevision Revision;
        public int Kills;
        public int Fish;
        public bool Guarding;

        public static C3ReplicaCombat Of(in C3ReplicatedCombatState state) =>
            new() { Revision = state.Revision, Kills = state.Kills, Fish = state.Fish, Guarding = state.Guarding };
    }

    public struct C3ReplicatedCollisionShape : IComponentData
    {
        public float Radius;
    }

    public struct C3ReplicaClock : IComponentData
    {
        public ulong LatestServerTick;
        public double ServerTickAtReceipt;
        public double ReceiptElapsedSeconds;
        // How late, in ticks, the earliest recent frame arrived for its tick
        // (C3ClientReplicationReceiveSystem.ApplyClock).
        public double ReceiptLagTicks;
        public double EstimatedServerTick;
        public double ViewTick;
        // The view's pace in nominal ticks per tick, the pace it settles on,
        // and when it last advanced (C3ClientReplicaClockSystem.Advance).
        public double PlaybackRate;
        public double SettledPlaybackRate;
        public double ViewElapsedSeconds;
        // The tick replicas are drawn at: the view tick, or behind it while
        // the evaluation catches up after a hold (C3ClientTemporalSamplingSystem).
        public double PresentedTick;

        // The simulation time replicas are drawn at, in seconds: what
        // animation and event effects play on, so they keep the match's pace
        // when it runs at another speed or the server falls behind real time.
        public readonly double PresentedSeconds =>
            TicksPerSecond == 0 ? 0d : PresentedTick / TicksPerSecond;
        public ushort TicksPerSecond;
        // The server sends a frame at least this often; a tick without one
        // changed no state.
        public ushort FramePeriodTicks;
        public ushort PresentationDelayTicks;
        public byte IsSynchronized;
    }

    public enum C3ReplicatedEventKind : byte
    {
        AttackStarted = 1,
        Shot = 2,
        Impact = 3,
        Death = 4,
        ConstructionCompleted = 5,
        ResearchCompleted = 6,
        // A melee blow: only its source and weapon slot go on the wire; the
        // replica sounds it at the source.
        MeleeRelease = 7
    }

    [InternalBufferCapacity(32)]
    // In a batch after the previous event (default for the first): sequence
    // and tick as their advance. A melee release carries its source and
    // weapon slot only.
    public partial struct C3ReplicatedEvent : IBufferElementData
    {
        [C3WireDelta(C3WireDeltaAttribute.Previous)]
        public ulong Sequence;
        [C3WireDelta(C3WireDeltaAttribute.Previous)]
        public ulong Tick;
        public C3ReplicatedEventKind Kind;
        public ulong SourceEntityId;
        [C3WireGroup(nameof(Kind), C3WireWhen.NotEqual, (ulong)C3ReplicatedEventKind.MeleeRelease)]
        public ulong TargetEntityId;
        [C3WireGroup(nameof(Kind), C3WireWhen.NotEqual, (ulong)C3ReplicatedEventKind.MeleeRelease)]
        [C3WireQuantized(C3WireQuantization.Position)]
        public float3 Position;
        public byte WeaponSlot;
        [C3WireGroup(nameof(Kind), C3WireWhen.NotEqual, (ulong)C3ReplicatedEventKind.MeleeRelease)]
        public uint Data;
        [C3WireGroup(nameof(Kind), C3WireWhen.Equal, (ulong)C3ReplicatedEventKind.Impact)]
        public uint Seed;

        public readonly bool IsValid =>
            Sequence != 0 &&
            C3Enums.IsDefined((C3ReplicatedEventKind)Kind) &&
            math.all(math.isfinite(Position));

        // A Shot's Data: 0 hosts its effects on the shooter's facing,
        // otherwise 1 + the heading of the shot in 1/65536 turns.
        public static uint ShotHeading(float2 direction)
        {
            float turns = math.atan2(direction.x, direction.y) / (2f * math.PI);
            return 1u + (uint)math.round((turns - math.floor(turns)) * 65536f) % 65536u;
        }

        public readonly bool TryShotHeading(out float3 forward)
        {
            if (Kind != C3ReplicatedEventKind.Shot || Data == 0)
            {
                forward = default;
                return false;
            }

            math.sincos((Data - 1u) / 65536f * 2f * math.PI, out float x, out float z);
            forward = new float3(x, 0f, z);
            return true;
        }

        partial void Unmarshalled(in C3ReplicatedEvent previous)
        {
            if (Sequence == previous.Sequence || !IsValid)
                throw new C3WireFormatException("The replicated event is invalid.");
        }
    }

    [InternalBufferCapacity(16)]
    public struct C3VisualEvent : IBufferElementData
    {
        public C3ReplicatedEvent Value;
    }

    public struct C3CombatPresentationCue : IComponentData
    {
        public ulong Sequence;
        public ulong Tick;
        public C3ReplicatedEventKind Kind;
        public ulong SourceEntityId;
        public ulong TargetEntityId;
        public float3 Position;
        public byte WeaponSlot;
        public uint Data;
    }

    internal struct C3ClientEventTrackState : IComponentData
    {
        public ulong LastReceivedSequence;
        public ulong LastPresentedSequence;
        // Counts the times a replay seek started the track over: event
        // sequences begin again, and every consumer's cursor with them.
        public uint Restarts;
    }

    [Flags]
    internal enum C3EntityBaselineFields : ushort
    {
        None = 0,
        Owner = 1 << 0,
        Definition = 1 << 1,
        Selectable = 1 << 2,
        CollisionShape = 1 << 3,
        NavigationObstacle = 1 << 4,
        EnvironmentResource = 1 << 5,
        SurfaceResource = 1 << 6,
        FieldGrowth = 1 << 7,
        Balloon = 1 << 8,
        // A spawn's parts after the baseline (C3ReplicaStateRecord), in
        // this order.
        Activity = 1 << 9,
        Combat = 1 << 10,
        Construction = 1 << 11,
        Cargo = 1 << 12,
        Movement = 1 << 13,
        // The pose at full precision, for anything but a unit and for what
        // turns off the vertical; otherwise its position goes in 1/256 m and
        // its rotation as a yaw.
        ExactPose = 1 << 14,
        // A scale other than 1.
        Scaled = 1 << 15
    }

    internal partial struct C3ReplicatedEntityBaseline
    {
        public ulong EntityId;
        public uint ContentId;
        public WorldObjectKind Kind;
        public C3EntityBaselineFields Fields;
        public byte IsProductionExitBirth;
        [C3WireGroup(nameof(Fields), (ulong)C3EntityBaselineFields.Owner)]
        public uint OwnerSlot;
        [C3WireGroup(nameof(Fields), (ulong)C3EntityBaselineFields.Definition)]
        public C3NationUnitIndex Definition;
        [C3WireGroup(nameof(Fields), (ulong)C3EntityBaselineFields.CollisionShape)]
        public float CollisionRadius;
        [C3WireGroup(nameof(Fields), (ulong)C3EntityBaselineFields.NavigationObstacle)]
        public C3ReplicatedNavigationObstacleState NavigationObstacle;
        [C3WireGroup(nameof(Fields), (ulong)C3EntityBaselineFields.SurfaceResource)]
        public C3ReplicatedSurfaceResourceState SurfaceResource;
        [C3WireGroup(nameof(Fields), (ulong)C3EntityBaselineFields.FieldGrowth)]
        public C3ReplicatedFieldGrowthState FieldGrowth;
        [C3WireGroup(nameof(Fields), (ulong)C3EntityBaselineFields.Balloon)]
        public ulong BalloonLaunchTick;
        [C3WireQuantized(C3WireQuantization.Position, Exact = nameof(Fields),
            ExactBits = (ulong)C3EntityBaselineFields.ExactPose)]
        public float3 Position;
        [C3WireQuantized(C3WireQuantization.Yaw, Exact = nameof(Fields),
            ExactBits = (ulong)C3EntityBaselineFields.ExactPose)]
        public quaternion Rotation;
        [C3WireGroup(nameof(Fields), (ulong)C3EntityBaselineFields.Scaled)]
        public float Scale;

        partial void Unmarshalled()
        {
            if ((Fields & C3EntityBaselineFields.Scaled) == 0) Scale = 1f;
            if (EntityId == 0 || ContentId == 0 || IsProductionExitBirth > 1 ||
                (Fields & C3EntityBaselineFields.Owner) != 0 && OwnerSlot == 0 ||
                (Fields & C3EntityBaselineFields.Definition) != 0 && !Definition.IsResolved ||
                (Fields & C3EntityBaselineFields.CollisionShape) != 0 &&
                (!float.IsFinite(CollisionRadius) || CollisionRadius <= 0f) ||
                !math.all(math.isfinite(Position)) || !math.all(math.isfinite(Rotation.value)) ||
                math.lengthsq(Rotation.value) <= 0.000001f || !float.IsFinite(Scale) || Scale <= 0f)
                throw new C3WireFormatException("The replicated entity baseline is invalid.");
            Rotation = math.normalize(Rotation);
        }
    }

    internal partial struct C3ReplicatedNavigationObstacleState
    {
        public const int MaximumCells = 1_000_000;

        public C3ReplicatedNavigationObstacleState(
            bool isPresent,
            int priority,
            int2[] resolvedCellOffsets)
        {
            IsPresent = isPresent;
            Priority = priority;
            ResolvedCellOffsets = resolvedCellOffsets;
        }

        public bool IsPresent;
        [C3WireGroup(nameof(IsPresent))]
        public int Priority;
        [C3WireGroup(nameof(IsPresent)), C3WireRows(MaximumCells)]
        public int2[] ResolvedCellOffsets;

        partial void Unmarshalled()
        {
            if (IsPresent && (Priority <= 0 || ResolvedCellOffsets.Length == 0))
                throw new C3WireFormatException("The replicated navigation obstacle state is invalid.");
        }
    }
}
