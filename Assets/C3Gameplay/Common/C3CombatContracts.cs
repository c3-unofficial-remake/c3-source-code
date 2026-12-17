// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Catalogs;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace C3Gameplay
{
    public enum C3CombatPhase : byte
    {
        Idle,
        Approaching,
        Retreating,
        Turning,
        WindingUp,
        Recovering
    }

    // A pending ACL callback has no deterministic future release tick. Keep
    // that distinct from a completed release and a failed callback so durable
    // replication never has to overload zero as an ambiguous timestamp.
    public enum C3CombatReleaseState : byte
    {
        None,
        Pending,
        Released,
        Failed
    }

    // Lifetime kills belong to the object, including across ownership changes.
    // Only lethal sourced damage writes this counter.
    [C3ScriptComponent]
    public struct C3UnitKillCount : IComponentData
    {
        public int Value;
    }

    [C3ScriptComponent(Client = true)]
    public struct C3CombatRuntime : IComponentData
    {
        public C3CombatPhase Phase;
        public C3CombatReleaseState ReleaseState;
        public byte WeaponSlot;
        public ulong TargetEntityId;
        public float2 TargetPoint;
        public float2 RetreatOrigin;
        public uint OrderRevision;
        public ulong StartTick;
        public ulong ReleaseTick;
        public ulong EndTick;
        // The original's actor frame credit is measured in 1/32 milliseconds. It is
        // intentionally carried from one ACL attack sequence to the next.
        public uint AnimationFrameCreditMilliseconds32;
        public byte AnimationReleaseReached;
        public byte AnimationSequenceComplete;
        // The original's entry transition (idle -> attack{slot}, e.g. prepare1)
        // this attack plays before its release callback; zero when the unit
        // already stood ready with the weapon.
        public int PrepareAdvances;
        public byte PrepareFromSlot;
        public ulong ChargeStartTick;
        public ulong ChargeReadyTick;
        // The ready stance a release leaves (the original's idle{slot}): the weapon
        // slot + 1. A plain move drops it; a chase
        // or attack-move keeps the weapon tag.
        public byte ReadySlot;
        // The weapon a finished attack lowered (slot + 1): the original keeps
        // the weapon tag, and so its death{slot}, until a plain move clears it.
        public byte LoweredSlot;
        // A move order from the ready stance lowers the weapon first (the
        // original's walk from idle{slot}, e.g. unprepare1): the slot + 1 and the ticks
        // it plays in. The unit does not walk before UnprepareEndTick.
        public byte UnprepareSlot;
        public ulong UnprepareStartTick;
        public ulong UnprepareEndTick;

        // The building last approached and the spot chosen for it: kept
        // until the unit takes another target or another order takes the
        // head. The server's alone.
        public ulong ApproachTargetEntityId;
        public float2 ApproachPoint;

        internal float2 AimDirection;
        internal float AimTurnSpeedRadians;
    }

    // The ready stance a release leaves (the original's idle{slot}); a plain move
    // explicitly drops it, while combat movement retains the weapon tag.
    public static class C3CombatReadyStance
    {
        public static bool Holds(in C3CombatRuntime runtime, int weaponSlot) =>
            runtime.ReadySlot == weaponSlot + 1;

        // walk{slot} from the walk or the stance playing raises the weapon
        // (infantry.acl: walk0 from walk plays prepare0); the unit holds
        // until it ends.
        public static void Charge(ref C3CombatRuntime runtime, ref C3WeaponMountBlob weapon,
            ref C3AnimationCyclesBlob animationCycles, C3SimulationClock clock)
        {
            C3AnimationCycleState walk = (C3AnimationCycleState)((int)C3AnimationCycleState.WalkWeapon1 + math.min((int)weapon.SourceSlot, 2));
            if (!C3WeaponKinds.IsMelee(weapon.Definition.Value.Kind) || !C3AnimationCycles.Has(ref animationCycles, walk) ||
                runtime.ReadySlot == runtime.WeaponSlot + 1) return;
            if (runtime.ChargeReadyTick != 0)
            {
                FinishCharge(ref runtime, clock.Tick);
                return;
            }
            runtime.PrepareFromSlot = runtime.ReadySlot;
            C3AnimationCycleState from = runtime.ReadySlot == 0 ? C3AnimationCycleState.Walk
                : (C3AnimationCycleState)((int)C3AnimationCycleState.IdleWeapon1 + math.min(runtime.ReadySlot - 1, 2));
            runtime.PrepareAdvances = C3AnimationCycles.TransitionFrames(ref animationCycles, walk, from);
            runtime.ChargeStartTick = clock.Tick;
            runtime.ChargeReadyTick = clock.Tick + (ulong)math.ceil(
                (double)runtime.PrepareAdvances * weapon.ChargeIntervalMilliseconds * clock.TicksPerSecond / 1000.0);
            FinishCharge(ref runtime, clock.Tick);
        }

        public static void FinishCharge(ref C3CombatRuntime runtime, ulong tick)
        {
            if (runtime.ChargeReadyTick != 0 && tick >= runtime.ChargeReadyTick)
                runtime.ReadySlot = (byte)(runtime.WeaponSlot + 1);
        }

        // Drops the stance through unprepare{slot}; the unit stands still
        // until it ends (C3UnitDeparture). The stance need not be a weapon
        // the unit carries: an attack-move draws weapon 0's.
        public static void Lower(ref C3CombatRuntime runtime, ref C3AnimationCyclesBlob animationCycles, float walkAnimationRate,
            C3SimulationClock clock)
        {
            byte slot = runtime.ReadySlot;
            runtime.ReadySlot = 0;
            int frames = slot == 0 ? 0 : C3AnimationCycles.TransitionFrames(ref animationCycles, C3AnimationCycleState.Walk,
                (C3AnimationCycleState)((int)C3AnimationCycleState.IdleWeapon1 + math.min(slot - 1, 2)));
            if (frames == 0 || clock.TicksPerSecond == 0) return;
            runtime.UnprepareSlot = slot;
            runtime.UnprepareStartTick = clock.Tick;
            // walk from idle{slot} plays at the walk's interval factor.
            runtime.UnprepareEndTick = clock.Tick + (ulong)math.ceil(
                (double)frames * C3AnimationCycles.IntervalMilliseconds(ref animationCycles, C3AnimationCycleState.Walk, walkAnimationRate) *
                clock.TicksPerSecond / 1000.0);
        }
    }

    // A unit its ACL holds still (raising or lowering a weapon before it
    // walks on) does not move; movement and its replicated key both wait.
    public static class C3UnitDeparture
    {
        public static bool Held(in ComponentLookup<C3AnimationRuntime> animationCycles, Entity entity) =>
            animationCycles.TryGetComponent(entity, out C3AnimationRuntime runtime) && C3AnimationCycles.Holds(runtime.Cursor);
    }

    [System.Flags]
    public enum C3CombatPolicyFlags : byte
    {
        None = 0,
        Retaliate = 1 << 0,
        AutoAcquire = 1 << 1,
        HoldGround = 1 << 2,
        Peace = 1 << 3
    }

    [C3ScriptComponent(Client = true, Writable = true)]
    public struct C3CombatPolicy : IComponentData
    {
        public C3CombatPolicyFlags Flags;
    }

    public enum C3CombatStateRequestKind : byte
    {
        ResetForDeath = 1,
        ResetForOrder = 2,
        ReleaseHold = 3,
        StartAttack = 4,
        HoldPosition = 5,
        EnableAttack = 6,
        DisableAttack = 7,
        BlockShots = 8,
        // Another order took the head: the spot chosen to approach a
        // building from is chosen afresh.
        ForgetApproach = 9
    }

    [InternalBufferCapacity(4)]
    public struct C3CombatStateRequest : IBufferElementData
    {
        public C3CombatStateRequestKind Kind;
    }

    [C3ScriptComponent(Client = true)]
    public struct C3UnitAttackCooldown : IComponentData
    {
        public ulong LastReleaseTick;
        public ulong ReadyTick;
    }

    // Shots fired in the current burst; persisted so Load resumes that burst.
    public struct C3WeaponVolley : IComponentData
    {
        public ushort Shots;
    }

    [C3ScriptComponent(Writable = true)]
    public struct C3CombatDecisionSchedule : IComponentData
    {
        public ulong NextTick;
    }

    internal struct C3CombatWorkQueueState : IComponentData
    {
    }

    internal struct C3CaptureRequest : IBufferElementData
    {
        public ulong Tick;
        public ulong CaptorEntityId;
        public ulong TargetEntityId;
        public uint RequestingPlayerSlot;
    }

    public struct C3CaptureSchedule : IComponentData
    {
        public ulong NextTick;
    }

    internal struct C3CombatDecisionQueued : IComponentData,
        IEnableableComponent
    {
    }

    internal struct C3CombatTurnQueued : IComponentData,
        IEnableableComponent
    {
    }

    internal struct C3CombatReleaseQueued : IComponentData,
        IEnableableComponent
    {
    }

    [InternalBufferCapacity(64)]
    internal struct C3CombatDecisionWork : IBufferElementData
    {
        public Entity Entity;
    }

    [InternalBufferCapacity(64)]
    internal struct C3CombatTurnWork : IBufferElementData
    {
        public Entity Entity;
    }

    [InternalBufferCapacity(64)]
    internal struct C3CombatReleaseWork : IBufferElementData
    {
        public Entity Entity;
    }

    // A source-supported building attacker shares the combat lifecycle with a
    // mobile unit without acquiring movement, navigation, or avoidance state.
    public struct C3StaticAttacker : IComponentData
    {
    }

    public struct C3ProjectileState : IComponentData
    {
        // Index into the catalog blob's Projectiles: the original's node flying.
        public int Node;
        public C3WeaponKind WeaponKind;
        public C3ProjectileCollisionPolicy CollisionPolicy;
        public C3AreaDamagePolicy AreaDamagePolicy;
        public byte WeaponSlot;
        public ulong SourceEntityId;
        public ulong TargetEntityId;
        public uint SourceOwnerSlot;
        // The shooter's definition: a replica draws the shell without
        // holding its shooter.
        public C3NationUnitIndex OwnerDefinition;
        public int AttackMask;
        public int Damage;
        public byte UseOwnerDamage;
        public float Radius;
        public float CollisionRadius;
        public float3 Velocity;
        public float Gravity;
        public float ProgressRemainder;
        public ulong SpawnTick;
        public ulong ExpirationTick;
        public uint Seed;
        public byte PendingDestroy;
        public byte Landed;
    }

    internal struct C3ProjectileGraphRuntime : IComponentData
    {
        public int NodeIndex;
        public C3NationUnitIndex OwnerDefinitionIndex;
        public float3 Destination;
    }

    internal struct C3ProjectileLaunchRequest : IBufferElementData
    {
        public C3ProjectileState State;
        public C3ProjectileGraphRuntime Graph;
        public float3 Position;
        public byte EmitShot;
    }

    public enum C3CombatEventKind : byte
    {
        AttackStarted = 1,
        Shot = 2,
        Impact = 3,
        Death = 4,
        MeleeRelease = 5
    }

    [InternalBufferCapacity(64)]
    public struct C3CombatEvent : IBufferElementData
    {
        public ulong Tick;
        public C3CombatEventKind Kind;
        public ulong SourceEntityId;
        public ulong TargetEntityId;
        public float3 Position;
        public byte WeaponSlot;
        public uint Data;
        public uint Seed;
    }

    internal struct C3CombatRandom : IComponentData
    {
        public uint Seed;
        public float2 LastPosition;
        public byte StandingTicks;
        public byte RetreatStandingTicks;

        public readonly float StandingSeconds => StandingTicks / 32f;
        public readonly float RetreatStandingSeconds => RetreatStandingTicks / 32f;
    }

    [InternalBufferCapacity(32)]
    internal struct C3DamageRequest : IBufferElementData
    {
        public ulong Tick;
        public ulong SourceEntityId;
        public ulong ProjectileEntityId;
        public ulong TargetEntityId;
        public C3WeaponKind WeaponKind;
        public int RawDamage;
        public float3 Position;
    }

    [InternalBufferCapacity(32)]
    internal struct C3DeferredDestruction : IBufferElementData
    {
        public Entity Entity;
    }

    internal static class C3CombatWorkQueues
    {
        public static void MarkDecision(
            EntityManager entityManager,
            Entity outbox,
            Entity entity)
        {
            if (!CanQueue(entityManager, outbox, entity) ||
                !entityManager.HasComponent<C3CombatDecisionQueued>(entity) ||
                entityManager.IsComponentEnabled<C3CombatDecisionQueued>(
                    entity))
            {
                return;
            }

            C3CombatDecisionSchedule schedule = entityManager
                .GetComponentData<C3CombatDecisionSchedule>(entity);
            schedule.NextTick = 0;
            entityManager.SetComponentData(entity, schedule);
            entityManager.SetComponentEnabled<C3CombatDecisionQueued>(
                entity,
                true);
            entityManager.GetBuffer<C3CombatDecisionWork>(outbox).Add(new()
            {
                Entity = entity
            });
        }

        public static void MarkRelease(
            EntityManager entityManager,
            Entity outbox,
            Entity entity)
        {
            if (!CanQueue(entityManager, outbox, entity) ||
                !entityManager.HasComponent<C3CombatReleaseQueued>(entity) ||
                entityManager.IsComponentEnabled<C3CombatReleaseQueued>(entity))
            {
                return;
            }

            entityManager.SetComponentEnabled<C3CombatReleaseQueued>(
                entity,
                true);
            entityManager.GetBuffer<C3CombatReleaseWork>(outbox).Add(new()
            {
                Entity = entity
            });
        }

        private static bool CanQueue(
            EntityManager entityManager,
            Entity outbox,
            Entity entity)
        {
            return outbox != Entity.Null &&
                entityManager.Exists(outbox) &&
                entityManager.Exists(entity);
        }
    }

    // C3CombatWorkQueues over lookups, for Burst jobs.
    internal struct C3CombatWorkQueueLookups
    {
        public Entity Outbox;
        [ReadOnly] public EntityStorageInfoLookup Entities;
        public ComponentLookup<C3CombatDecisionQueued> DecisionQueued;
        public ComponentLookup<C3CombatDecisionSchedule> DecisionSchedules;
        public BufferLookup<C3CombatDecisionWork> DecisionWork;
        public ComponentLookup<C3CombatReleaseQueued> ReleaseQueued;
        public BufferLookup<C3CombatReleaseWork> ReleaseWork;

        public static C3CombatWorkQueueLookups Create(ref SystemState state, Entity outbox) => new()
        {
            Outbox = outbox,
            Entities = state.GetEntityStorageInfoLookup(),
            DecisionQueued = state.GetComponentLookup<C3CombatDecisionQueued>(),
            DecisionSchedules = state.GetComponentLookup<C3CombatDecisionSchedule>(),
            DecisionWork = state.GetBufferLookup<C3CombatDecisionWork>(),
            ReleaseQueued = state.GetComponentLookup<C3CombatReleaseQueued>(),
            ReleaseWork = state.GetBufferLookup<C3CombatReleaseWork>()
        };

        public void MarkDecision(Entity entity)
        {
            if (!CanQueue(entity) || !DecisionQueued.HasComponent(entity) ||
                DecisionQueued.IsComponentEnabled(entity))
                return;
            C3CombatDecisionSchedule schedule = DecisionSchedules[entity];
            schedule.NextTick = 0;
            DecisionSchedules[entity] = schedule;
            DecisionQueued.SetComponentEnabled(entity, true);
            DecisionWork[Outbox].Add(new C3CombatDecisionWork { Entity = entity });
        }

        public void MarkRelease(Entity entity)
        {
            if (!CanQueue(entity) || !ReleaseQueued.HasComponent(entity) ||
                ReleaseQueued.IsComponentEnabled(entity))
                return;
            ReleaseQueued.SetComponentEnabled(entity, true);
            ReleaseWork[Outbox].Add(new C3CombatReleaseWork { Entity = entity });
        }

        private bool CanQueue(Entity entity) =>
            Outbox != Entity.Null && Entities.Exists(Outbox) && Entities.Exists(entity);
    }

    public struct C3CombatTerrainBlob
    {
        public const int WaterBucketSize = 8;
        public int Width;
        public int Height;
        public BlobArray<float> Heights;
        public BlobArray<float4> WaterBounds;
        public BlobArray<float> WaterHeights;
        public float WaterSurfaceOffset;
        public int2 WaterBucketDimensions;
        public BlobArray<int2> WaterBuckets;
        public BlobArray<int> WaterBucketFields;

        // The highest water mesh covering the point. Ground may cover the mesh in the shallows.
        public bool TryWaterSurfaceHeight(float2 position, out float height)
        {
            height = WaterFieldHeight(position) + WaterSurfaceOffset;
            return math.isfinite(height);
        }

        public float ShipHeight(float2 position)
        {
            float ground = GroundHeight(position);
            if (!TryWaterSurfaceHeight(position, out float water)) return ground;
            // Stock ships stand at sea level, a few millimetres above the mesh.
            const float seaSurface = C3Ship.SeaLevel + WorldTerrainBlueprint.DefaultWaterSurfaceOffset;
            if (WaterSurfaceOffset == WorldTerrainBlueprint.DefaultWaterSurfaceOffset && water == seaSurface)
                water = C3Ship.Waterline;
            return math.max(ground, water);
        }

        internal float GroundHeight(float2 position)
        {
            float x = math.clamp(position.x + Width * 0.5f, 0f, Width);
            float z = math.clamp(position.y + Height * 0.5f, 0f, Height);
            int left = (int)math.floor(x);
            int bottom = (int)math.floor(z);
            int right = math.min(left + 1, Width);
            int top = math.min(bottom + 1, Height);
            float horizontal = x - left;
            float vertical = z - bottom;
            float lower = math.lerp(Heights[left * (Height + 1) + bottom], Heights[right * (Height + 1) + bottom], horizontal);
            float upper = math.lerp(Heights[left * (Height + 1) + top], Heights[right * (Height + 1) + top], horizontal);
            return math.lerp(lower, upper, vertical);
        }

        internal float WaterFieldHeight(float2 position)
        {
            float height = float.NegativeInfinity;
            if (WaterBuckets.Length == 0) return height;
            int2 range = WaterBucketRange((int2)math.floor(WaterBucketPosition(position)));
            for (int item = range.x; item < range.x + range.y; item++)
            {
                int index = WaterBucketFields[item];
                float4 bounds = WaterBounds[index];
                if (position.x >= bounds.x && position.x <= bounds.z &&
                    position.y >= bounds.y && position.y <= bounds.w)
                    height = math.max(height, WaterHeights[index]);
            }
            return height;
        }

        // Walk only the buckets crossed by the segment. Within a bucket,
        // intersect the actual water planes to preserve the fields' edges.
        internal bool TryIntersectWater(float3 start, float3 end, out float3 hit)
        {
            hit = default;
            float3 delta = end - start;
            if (delta.y == 0f || WaterBuckets.Length == 0)
                return false;

            float2 origin = WaterBucketPosition(start.xz);
            float2 direction = delta.xz / WaterBucketSize;
            int2 cell = (int2)math.floor(origin);
            int2 step = math.select(new int2(-1), new int2(1), direction > 0f);
            float2 boundary = cell + math.select(int2.zero, new int2(1), direction > 0f);
            float2 next = new(
                direction.x == 0f ? float.PositiveInfinity : (boundary.x - origin.x) / direction.x,
                direction.y == 0f ? float.PositiveInfinity : (boundary.y - origin.y) / direction.y);
            float2 stride = new(
                direction.x == 0f ? float.PositiveInfinity : 1f / math.abs(direction.x),
                direction.y == 0f ? float.PositiveInfinity : 1f / math.abs(direction.y));
            float entry = 0f;
            while (true)
            {
                float exit = math.min(1f, math.cmin(next));
                float closest = float.PositiveInfinity;
                int2 range = WaterBucketRange(cell);
                for (int item = range.x; item < range.x + range.y; item++)
                {
                    int index = WaterBucketFields[item];
                    float height = WaterHeights[index] + WaterSurfaceOffset;
                    float time = (height - start.y) / delta.y;
                    if (time < entry || time > exit || time >= closest)
                        continue;

                    float3 point = start + delta * time;
                    float4 bounds = WaterBounds[index];
                    if (math.all(point.xz >= bounds.xy) && math.all(point.xz <= bounds.zw) &&
                        height > GroundHeight(point.xz))
                    {
                        closest = time;
                        hit = new float3(point.x, height, point.z);
                    }
                }

                if (closest < float.PositiveInfinity)
                    return true;
                if (exit >= 1f)
                    return false;

                entry = exit;
                if (next.x < next.y)
                {
                    cell.x += step.x;
                    next.x += stride.x;
                }
                else
                {
                    cell.y += step.y;
                    next.y += stride.y;
                }
            }
        }

        private float2 WaterBucketPosition(float2 position) =>
            (position + new float2(Width, Height) * 0.5f) / WaterBucketSize;

        private int2 WaterBucketRange(int2 cell)
        {
            cell = math.clamp(cell, int2.zero, WaterBucketDimensions - 1);
            return WaterBuckets[cell.y * WaterBucketDimensions.x + cell.x];
        }
    }

    public struct C3CombatTerrain : IComponentData
    {
        public BlobAssetReference<C3CombatTerrainBlob> Blob;
    }
}
