// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Runtime.CompilerServices;
using C3Navigation;
using C3World;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Transforms;

namespace C3Gameplay
{
    public partial class C3UnitCollisionSystem
    {
        private const byte ProxyBuilding = 1;
        private const byte ProxyNavigating = 2;
        private const byte ProxyExtendedContact = 4;
        private const byte ProxyUnplayable = 8;

        // Walls use the stationary-blocker reach and take none of the push.
        private const float WallAvoidReachFactor = 2f;
        private static C3UnitCollisionBody WallBody(float broadphaseRadius) => new()
        {
            Radius = broadphaseRadius / WallAvoidReachFactor,
            BroadphaseRadius = broadphaseRadius,
            Mass = 10000f
        };

        // Compact per-unit broadphase snapshot indexed by StateIndex so the
        // neighbour scan avoids random ECS chunk lookups on every visit.
        private struct UnitProxy
        {
            public float2 Position;
            public float Radius;
            public float BroadphaseRadius;
            public byte Flags;
        }

        private struct SelectedContact
        {
            public float2 Position;
            public float Radius;
        }

        [BurstCompile]
        private struct BuildProxiesJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public ComponentTypeHandle<LocalTransform> Transforms;
            [ReadOnly] public ComponentTypeHandle<C3UnitCollisionBody> Bodies;
            [ReadOnly] public ComponentTypeHandle<C3UnitActivity> Activities;
            [ReadOnly] public ComponentTypeHandle<C3MissionUnplayable> Unplayable;
            [ReadOnly] public NativeParallelHashMap<Entity, C3UnitCollisionGrid.Entry> Entries;
            [NativeDisableParallelForRestriction] public NativeArray<UnitProxy> Proxies;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                NativeArray<Entity> entities = chunk.GetNativeArray(Entities);
                NativeArray<LocalTransform> transforms = chunk.GetNativeArray(ref Transforms);
                NativeArray<C3UnitCollisionBody> bodies = chunk.GetNativeArray(ref Bodies);
                NativeArray<C3UnitActivity> activities = chunk.GetNativeArray(ref Activities);
                byte contactFlags = chunk.Has(ref Unplayable) ? ProxyUnplayable : (byte)0;
                for (int index = 0; index < chunk.Count; index++)
                {
                    if (!Entries.TryGetValue(entities[index], out var entry)) continue;
                    C3UnitCollisionBody body = bodies[index];
                    C3UnitActivityKind kind = activities[index].Kind;
                    byte flags = contactFlags;
                    if (kind == C3UnitActivityKind.Building) flags |= ProxyBuilding;
                    else if (kind == C3UnitActivityKind.Navigating) flags |= ProxyNavigating;
                    float broadphaseRadius = math.max(body.Radius, body.BroadphaseRadius);
                    if (entry.Radius > broadphaseRadius) flags |= ProxyExtendedContact;
                    Proxies[entry.StateIndex] = new UnitProxy
                    {
                        Position = transforms[index].Position.xz,
                        Radius = body.Radius,
                        BroadphaseRadius = broadphaseRadius,
                        Flags = flags
                    };
                }
            }
        }
        // Separate static initialization from the managed tick metadata marker.
        private static class UnitProfile
        {
            public static readonly ProfilerMarker Solve = new("C3.Collision.Unit.Solve");
            public static readonly ProfilerMarker Scan = new("C3.Collision.Unit.Scan");
            public static readonly ProfilerMarker Grid = new("C3.Collision.Unit.Grid");
            public static readonly ProfilerMarker Mass = new("C3.Collision.Unit.Mass");
            public static readonly ProfilerMarker Terrain = new("C3.Collision.Unit.Terrain");
            public static readonly ProfilerMarker Wake = new("C3.Collision.Unit.Wake");
            public static readonly ProfilerMarker Residual = new("C3.Collision.Unit.Residual");
            public static readonly ProfilerMarker Commit = new("C3.Collision.Unit.Commit");
            public static readonly ProfilerMarker Writes = new("C3.Collision.Unit.CommitWrites");
            public static readonly ProfilerMarker Avoid = new("C3.Collision.Unit.Avoid");
        }

        // cos 45 degrees: half of the original's 90-degree collision cone.
        private const float FrontConeCosine = 0.70710678f;

        // The enemy a moving unit engages among its contacts: its current
        // target whenever that one is in contact, else the nearest, in any
        // visit order.
        internal struct ContactChoice
        {
            public Entity Enemy;
            private float distanceSquared;
            private bool target;

            public static ContactChoice None => new() { distanceSquared = float.MaxValue };

            public bool Accepts(bool isTarget, float candidateDistanceSquared) =>
                !target && (isTarget || candidateDistanceSquared < distanceSquared);

            public void Take(Entity enemy, bool isTarget, float candidateDistanceSquared)
            {
                Enemy = enemy;
                target = isTarget;
                distanceSquared = candidateDistanceSquared;
            }
        }

        // Workers write separate cache lines while collecting statistics.
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit, Size = 64)]
        private struct CollisionCounts
        {
            [System.Runtime.InteropServices.FieldOffset(0)]
            public int Visits;
            [System.Runtime.InteropServices.FieldOffset(4)]
            public int Responses;
        }

        private struct CollisionCorrection
        {
            public float2 Displacement;
            public float2 HeldDestination;
            public bool DestinationHeld;
            public Entity Primary;
            public Entity Avoid;
            public Entity WallAvoid;
            public int Stationary;
            public bool Dirty;
            public bool Contact;
        }

        private struct CollisionSnapshot
        {
            [ReadOnly] public C3UnitCollisionGrid Grid;
            [ReadOnly] public ComponentLookup<LocalTransform> Transforms;
            [ReadOnly] public ComponentLookup<C3UnitCollisionBody> Bodies;
            [ReadOnly] public ComponentLookup<C3UnitActivity> Activities;
            [ReadOnly] public ComponentLookup<WorldEntityIdentity> Ids;
            [ReadOnly] public ComponentLookup<WorldEntityOwner> Owners;
            [ReadOnly] public C3UnitCollisionGrid Walls;
            [ReadOnly] public NativeParallelHashMap<Entity, float2> WallCenters;
            [ReadOnly] public BufferLookup<C3LifeRequest> WallRemovals;
            public bool HasWalls;
            public ulong Tick;

            public uint OwnerOf(Entity entity) => Owners.TryGetComponent(entity, out WorldEntityOwner owner)
                ? owner.SlotId.Value : C3UnitCollisionGrid.NoOwner;

            public bool TryWallBody(Entity entity, out C3UnitCollisionBody body)
            {
                if (Walls.Entries.TryGetValue(entity, out var entry) &&
                    (!WallRemovals.TryGetBuffer(entity, out var removals) || removals.IsEmpty))
                {
                    body = WallBody(entry.Radius);
                    return true;
                }
                body = default;
                return false;
            }

            public bool Overlaps(Entity other, float2 position, float radius, bool broadphase, out float distanceSquared)
            {
                distanceSquared = 0;
                if (Activities[other].Kind == C3UnitActivityKind.Building) return false;
                var otherBody = Bodies[other];
                radius += broadphase ? math.max(otherBody.Radius, otherBody.BroadphaseRadius) : otherBody.Radius;
                distanceSquared = math.distancesq(position, Transforms[other].Position.xz);
                return distanceSquared < radius * radius;
            }
        }

        private struct ScanHistory
        {
            public Entity Owner;
            public float2 Position;
            public float Radius;
            public ulong LastTick;
            public ulong Started;
        }

        private struct ContactGeometry
        {
            [ReadOnly] public ComponentLookup<C3NationUnitIndex> Definitions;
            [ReadOnly] public BlobAssetReference<C3NationUnitCatalogBlob> Catalog;

            public float4 Bounds(Entity entity, float radius)
            {
                if (!Catalog.IsCreated || !Definitions.TryGetComponent(entity, out var index) || !index.IsResolved)
                    return default;
                ref C3NationUnitCatalogBlob catalog = ref Catalog.Value;
                if (index.Value >= (uint)catalog.NationUnits.Length) return default;
                float4 bounds = catalog.DefinitionAt((int)index.Value).ContactBounds;
                return bounds.x > 0f ? math.max(bounds, new float4(radius)) : default;
            }

            public float GridRadius(Entity entity, uint owner, in C3UnitCollisionBody body)
            {
                float physicalRadius = math.max(body.Radius, body.BroadphaseRadius);
                return owner == C3UnitCollisionGrid.NoOwner ? physicalRadius
                    : math.max(physicalRadius, math.cmax(Bounds(entity, body.Radius)));
            }
        }

        [BurstCompile]
        private struct ResetWakeJob : IJob
        {
            public NativeList<Entity> Woken;
            public NativeParallelHashSet<Entity> WakeSet;
            public void Execute()
            {
                // Remove only the previously used entries, not the set capacity.
                foreach (Entity entity in Woken) WakeSet.Remove(entity);
                Woken.Clear();
            }
        }

        [BurstCompile]
        private struct CollectWokenJob : IJob
        {
            public NativeQueue<Entity> Queue;
            public NativeList<Entity> Woken;
            public void Execute()
            {
                while (Queue.TryDequeue(out Entity entity)) Woken.AddNoResize(entity);
            }
        }

        [BurstCompile]
        private struct FindGridMovesJob : IJobParallelForDefer
        {
            [ReadOnly] public NativeArray<Entity> Entities;
            [ReadOnly] public ComponentLookup<LocalTransform> Transforms;
            [ReadOnly] public ComponentLookup<C3UnitCollisionBody> Bodies;
            [ReadOnly] public ComponentLookup<WorldEntityIdentity> Ids;
            [ReadOnly] public ComponentLookup<WorldEntityOwner> Owners;
            [ReadOnly] public C3UnitCollisionGrid Grid;
            public ContactGeometry ContactShapes;
            public NativeList<C3UnitCollisionGrid.Entry>.ParallelWriter Moves;
            [ReadOnly] public NativeParallelHashMap<Entity, C3UnitSpatialIndex.C3UnitSpatialEntry> SpatialEntries;
            public NativeList<C3UnitSpatialIndex.C3UnitSpatialEntry>.ParallelWriter SpatialMoves;
            public void Execute(int index)
            {
                Entity entity = Entities[index];
                var pose = Transforms[entity];
                var body = Bodies[entity];
                uint owner = Owners.TryGetComponent(entity, out WorldEntityOwner slot)
                    ? slot.SlotId.Value : C3UnitCollisionGrid.NoOwner;
                var next = C3UnitCollisionGrid.Entry.At(entity, Ids[entity].Id.Value, pose.Position.xz,
                    ContactShapes.GridRadius(entity, owner, in body), owner);
                if (Grid.HasMoved(next)) Moves.AddNoResize(next);
                // Motion is already passable. Only keep the spatial cells current;
                // the collision commit handles reseats caused by actual pushes.
                if (C3UnitSpatialGrid.TryMove(SpatialEntries, entity, pose.Position,
                    math.max(body.Radius, body.BroadphaseRadius), out var spatial)) SpatialMoves.AddNoResize(spatial);
            }
        }

        [BurstCompile]
        private struct MoveGridJob : IJob
        {
            public C3UnitCollisionGrid Grid;
            [ReadOnly] public NativeArray<C3UnitCollisionGrid.Entry> Moves;
            public void Execute() { foreach (var entry in Moves) Grid.Move(entry); }
        }

        [BurstCompile]
        private struct ReseatGridJob : IJob
        {
            public C3UnitCollisionGrid Grid;
            public NativeList<C3UnitCollisionGrid.Entry> Moves;
            public void Execute()
            {
                foreach (var entry in Moves) Grid.Move(entry);
                Moves.Clear();
            }
        }

        [BurstCompile]
        private struct SolveCollisionJob : IJobParallelForDefer
        {
            [ReadOnly] public NativeArray<Entity> Entities;
            public CollisionSnapshot Snapshot;
            [ReadOnly] public NativeArray<UnitProxy> Proxies;
            [ReadOnly] public ComponentLookup<C3UnitCollisionDirty> Dirty;
            [NativeDisableParallelForRestriction] public NativeArray<CollisionCorrection> Corrections;
            [NativeDisableParallelForRestriction] public NativeArray<ScanHistory> Scans;
            [ReadOnly] public ComponentLookup<C3UnitNavigationTraversal> Traversals;
            [ReadOnly] public BufferLookup<C3NavigationWaypoint> Waypoints;
            [ReadOnly] public BlobAssetReference<C3NavigationMapBlob> Map;
            [ReadOnly] public C3NavigationDynamicTags DynamicTags;
            public bool Wake;
            public bool ProfileDetails;
            public NativeParallelHashSet<Entity>.ParallelWriter WakeSet;
            public NativeQueue<Entity>.ParallelWriter WakeQueue;
            [NativeDisableParallelForRestriction] public NativeArray<CollisionCounts> Counts;
            [ReadOnly] public ComponentLookup<C3CombatRuntime> CombatRuntimes;
            public ContactGeometry ContactShapes;
            public C3DiplomacySnapshot Diplomacy;
            public NativeList<C3UnitContact>.ParallelWriter Contacts;
            // MembersPerQuery for the units and as many for the walls, per thread.
            [NativeDisableParallelForRestriction] public NativeArray<C3UnitCollisionGrid.Member> Scratch;
            [Unity.Collections.LowLevel.Unsafe.NativeSetThreadIndex] private int threadIndex;

            private static bool Nearer(float2 position, Entity entity, float2 than, Entity thanEntity, float2 point) =>
                Nearer(math.distancesq(position, point), entity, math.distancesq(than, point), thanEntity);

            private static bool Nearer(float mine, Entity entity, float theirs, Entity thanEntity) =>
                mine < theirs || mine == theirs && entity.Index < thanEntity.Index;

            private bool HoldsEnd(Entity other, float2 otherPosition, Entity entity, float2 position, float2 destination,
                float contactRadius)
            {
                if (!Waypoints.TryGetBuffer(other, out DynamicBuffer<C3NavigationWaypoint> path) || path.Length == 0)
                    return false;
                float2 end = path[path.Length - 1].Position;
                return math.distancesq(position, end) < contactRadius * contactRadius &&
                    (Nearer(otherPosition, other, position, entity, destination) ||
                     Nearer(math.distancesq(otherPosition, end), other, math.distancesq(position, destination), entity));
            }

            private void ScanWalls(in C3UnitCollisionGrid.Members neighbours,
                LocalTransform pose, C3UnitCollisionBody body, WorldEntityId id, bool moving,
                ref CollisionCorrection result, ref FixedList512Bytes<SelectedContact> selected,
                ref CollisionCounts counts, ref bool overlap)
            {
                float radius = math.max(body.Radius, body.BroadphaseRadius);
                float closestAhead = float.MaxValue;
                float2 facing = C3UnitCollisionResolution.Facing(pose);
                for (int index = 0; index < neighbours.Length; index++)
                {
                    var member = neighbours[index];
                    counts.Visits++;
                    if (!Snapshot.TryWallBody(member.Entity, out var wall)) continue;
                    float2 center = Snapshot.WallCenters[member.Entity];
                    float2 delta = center - pose.Position.xz;
                    float distance = math.lengthsq(delta);
                    float reach = radius + wall.BroadphaseRadius;
                    if (distance >= reach * reach) continue;
                    result.Stationary++;
                    if (result.Primary == Entity.Null) result.Primary = member.Entity;
                    if (moving && distance < closestAhead && math.dot(facing, math.normalizesafe(delta)) > .7f)
                    {
                        closestAhead = distance;
                        result.WallAvoid = member.Entity;
                        result.Primary = member.Entity;
                    }

                    float contactRadius = body.Radius + wall.Radius;
                    if (distance >= contactRadius * contactRadius) continue;
                    result.Contact = true;
                    if (selected.Length == MaximumResponses)
                    {
                        overlap = true;
                        continue;
                    }
                    selected.Add(new SelectedContact { Position = center, Radius = wall.Radius });
                    var wallPose = LocalTransform.FromPosition(new float3(center.x, 0f, center.y));
                    float2 displacement = C3UnitSeparation.Displacement(pose, body, id, wallPose, wall,
                        new WorldEntityId(member.Id), moving, false);
                    result.Displacement += displacement;
                    if (math.lengthsq(displacement) > 0) counts.Responses++;
                }
            }

            private float FirstWallContact(in C3UnitCollisionGrid.Members walls,
                float2 start, float2 step, float radius, out float2 normal)
            {
                normal = default;
                float fraction = 1f;
                float2 destination = start + step;
                step = destination - start;
                float lengthSquared = math.lengthsq(step);
                for (int index = 0; index < walls.Length; index++)
                {
                    var member = walls[index];
                    if (!Snapshot.TryWallBody(member.Entity, out var wall)) continue;
                    float2 center = Snapshot.WallCenters[member.Entity];
                    float2 offset = start - center;
                    float combined = radius + wall.Radius;
                    float distanceSquared = math.lengthsq(offset);
                    float gap = distanceSquared - combined * combined;
                    if (gap <= 0f)
                    {
                        if (math.distancesq(destination, center) >= distanceSquared) continue;
                        normal = math.normalizesafe(offset);
                        return 0f;
                    }
                    float approach = math.dot(offset, step);
                    if (approach >= 0f) continue;
                    float discriminant = approach * approach - lengthSquared * gap;
                    if (discriminant <= 0f) continue;
                    float hit = gap / (-approach + math.sqrt(discriminant));
                    if (hit >= fraction) continue;
                    fraction = hit;
                    normal = math.normalizesafe(offset + step * hit);
                }
                return fraction;
            }

            private float2 ClampWallPush(in C3UnitCollisionGrid.Members walls,
                float2 start, float2 step, float radius, C3NavigationTraversalProfile traversal)
            {
                float fraction = FirstWallContact(in walls, start, step, radius, out float2 normal);
                if (fraction >= 1f) return step;

                // Leave room for the tangent to round to a representable world
                // position, especially when it starts inside the circle.
                float rounding = math.max(1f, math.cmax(math.abs(start))) * math.EPSILON;
                float length = math.length(step);
                float intoWall = math.min(0f, math.dot(step, normal));
                float2 slide = step + normal * ((1f - fraction) * (math.min(rounding, length) - intoWall));
                float slideLength = math.length(slide);
                if (slideLength > length) slide *= length / slideLength;
                slide = C3NavigationMapQueries.ClampPush(ref Map.Value, DynamicTags, start, slide, traversal);
                float limit = FirstWallContact(in walls, start, slide, radius, out _);
                if (limit >= 1f) return slide;
                float2 prefix = slide * limit;
                return FirstWallContact(in walls, start, prefix, radius, out _) >= 1f ? prefix : default;
            }

            // Reuse the bounded sample without keeping engagement data live
            // across the physical separation loop.
            [MethodImpl(MethodImplOptions.NoInlining)]
            private void SelectContact(Entity entity, uint owner, float radius, float2 position, float2 facing,
                in C3UnitCollisionGrid.Members neighbours)
            {
                if (!CombatRuntimes.TryGetComponent(entity, out C3CombatRuntime runtime) ||
                    runtime.Phase == C3CombatPhase.Retreating)
                    return;

                float4 bounds = ContactShapes.Bounds(entity, radius);
                if (bounds.x <= 0f) return;
                float reach = math.cmax(bounds);
                float maximumRadius = Snapshot.Grid.MaximumRadius;
                ContactChoice choice = ContactChoice.None;
                for (int index = 0; index < neighbours.Length; index++)
                {
                    var member = neighbours[index];
                    if (member.Owner == owner || member.Owner == C3UnitCollisionGrid.NoOwner) continue;
                    UnitProxy other = Proxies[member.StateIndex];
                    if ((other.Flags & (ProxyBuilding | ProxyUnplayable)) != 0) continue;
                    float2 offset = other.Position - position;
                    float otherReach = (other.Flags & ProxyExtendedContact) != 0
                        ? maximumRadius : other.BroadphaseRadius;
                    if (math.cmax(math.abs(offset)) > reach + otherReach) continue;
                    float distance = math.lengthsq(offset);
                    bool isTarget = member.Id == runtime.TargetEntityId;
                    if (choice.Accepts(isTarget, distance) &&
                        math.dot(facing, math.normalizesafe(offset)) >= FrontConeCosine &&
                        C3Diplomacy.IsHostile(in Diplomacy, owner, member.Owner))
                    {
                        float4 otherBounds = ContactShapes.Bounds(member.Entity, other.Radius);
                        if (otherBounds.x > 0f && math.all(new float4(offset, -offset) <= bounds + otherBounds.zwxy))
                            choice.Take(member.Entity, isTarget, distance);
                    }
                }

                if (choice.Enemy != Entity.Null)
                    Contacts.AddNoResize(new C3UnitContact { Unit = entity, Enemy = choice.Enemy });
            }

            public void Execute(int index)
            {
                bool profile = ProfileDetails && (index & 63) == 0;
                if (profile) UnitProfile.Solve.Begin();
                Entity entity = Entities[index];
                C3UnitCollisionGrid.Entry gridEntry = Snapshot.Grid.Entries[entity];
                int slot = gridEntry.StateIndex;
                CollisionCorrection result = default;
                UnitProxy selfProxy = Proxies[slot];
                if ((selfProxy.Flags & ProxyBuilding) != 0)
                {
                    Corrections[slot] = result;
                    if (profile) UnitProfile.Solve.End();
                    return;
                }
                var original = Snapshot.Transforms[entity];
                var body = Snapshot.Bodies[entity];
                WorldEntityId id = new(gridEntry.Member.Id);
                bool moving = (selfProxy.Flags & ProxyNavigating) != 0;
                float radius = selfProxy.BroadphaseRadius;
                float scanRadius = gridEntry.Radius;
                float maximumRadius = Snapshot.Grid.MaximumRadius;
                float reach = radius + maximumRadius;
                float reachSquared = reach * reach;
                float2 facing = C3UnitCollisionResolution.Facing(original);
                if (profile) UnitProfile.Scan.Begin();
                if (profile) UnitProfile.Grid.Begin();
                int scratch = threadIndex * 2 * C3UnitCollisionGrid.MembersPerQuery;
                var neighbours = Snapshot.Grid.NeighbourMembers(original.Position.xz, scanRadius, id.Value, Snapshot.Tick,
                    out int period, Scratch.GetSubArray(scratch, C3UnitCollisionGrid.MembersPerQuery));
                if (profile) UnitProfile.Grid.End();
                var previous = Scans[slot];
                ulong started = previous.Owner == entity && previous.LastTick + 1 == Snapshot.Tick &&
                    math.all(previous.Position == original.Position.xz) && previous.Radius == scanRadius
                    ? previous.Started : Snapshot.Tick;
                Scans[slot] = new ScanHistory { Owner = entity, Position = original.Position.xz,
                    Radius = scanRadius, LastTick = Snapshot.Tick, Started = started };
                bool overlap = false;
                // A walker pushed off a point another body holds still stands
                // within its arrival distance; a hull is several times wider,
                // so a ship touching the holder ends its move there instead.
                // Only a holder nearer the point than this ship holds it, so
                // of two ships after one point the farther yields and the
                // nearer gets there (a ferry moors) instead of both stopping
                // short. A holder under way holds the point only while this
                // ship holds the holder's own end too, and is the nearer of
                // the two to its own end or this ship's; otherwise it sails
                // on. Two ships whose ends overlap so always leave one to
                // yield, instead of pressing on each other short of both.
                bool ship = false;
                float2 destination = default;
                if (moving && Traversals[entity].Kind == C3NavigationTraversalKind.Water &&
                    Waypoints.TryGetBuffer(entity, out DynamicBuffer<C3NavigationWaypoint> path) && path.Length != 0)
                {
                    ship = true;
                    destination = path[path.Length - 1].Position;
                }
                FixedList512Bytes<SelectedContact> selected = default;
                var walls = new C3UnitCollisionGrid.Members(Scratch.GetSubArray(scratch + C3UnitCollisionGrid.MembersPerQuery,
                    C3UnitCollisionGrid.MembersPerQuery));
                var counts = Counts[threadIndex];
                if (Snapshot.HasWalls && body.CanMove &&
                    Traversals[entity].Kind == C3NavigationTraversalKind.Land)
                {
                    float wallReach = math.max(radius, body.Radius + body.MaximumSeparationStep);
                    walls = Snapshot.Walls.NeighbourMembers(original.Position.xz, wallReach, id.Value, Snapshot.Tick,
                        out int wallPeriod, Scratch.GetSubArray(scratch + C3UnitCollisionGrid.MembersPerQuery,
                            C3UnitCollisionGrid.MembersPerQuery));
                    ScanWalls(in walls, original, body, id, moving, ref result, ref selected, ref counts, ref overlap);
                    period = math.max(period, wallPeriod);
                }
                for (int visit = 0; visit < neighbours.Length; visit++)
                {
                    C3UnitCollisionGrid.Member member = neighbours[visit];
                    Entity other = member.Entity;
                    if (other == entity) continue;
                    UnitProxy otherProxy = Proxies[member.StateIndex];
                    if ((otherProxy.Flags & ProxyBuilding) != 0) continue;
                    counts.Visits++;
                    float2 otherPosition = otherProxy.Position;
                    float distance = math.distancesq(original.Position.xz, otherPosition);
                    if (distance >= reachSquared) continue;
                    float broadphase = radius + otherProxy.BroadphaseRadius;
                    if (distance >= broadphase * broadphase) continue;
                    bool otherMoving = (otherProxy.Flags & ProxyNavigating) != 0;
                    if (!otherMoving)
                    {
                        result.Stationary++;
                        if (result.Primary == Entity.Null) result.Primary = other;
                    }
                    if (moving && result.Avoid == Entity.Null &&
                        (!otherMoving || id.Value < member.Id) &&
                        math.dot(facing,
                            math.normalizesafe(otherPosition - original.Position.xz)) > .7f)
                        result.Avoid = other;

                    float contactRadius = body.Radius + otherProxy.Radius;
                    if (distance >= contactRadius * contactRadius) continue;
                    result.Contact = true;
                    if (ship && Traversals[other].Kind == C3NavigationTraversalKind.Water &&
                        math.distancesq(otherPosition, destination) < contactRadius * contactRadius &&
                        (otherMoving
                            ? HoldsEnd(other, otherPosition, entity, original.Position.xz, destination, contactRadius)
                            : Nearer(otherPosition, other, original.Position.xz, entity, destination)))
                    {
                        result.DestinationHeld = true;
                        result.HeldDestination = destination;
                    }
                    if (profile) UnitProfile.Wake.Begin();
                    if (Wake && !otherMoving && !Dirty.IsComponentEnabled(other) && WakeSet.Add(other))
                        WakeQueue.Enqueue(other);
                    if (profile) UnitProfile.Wake.End();
                    if (selected.Length == MaximumResponses)
                    {
                        overlap = true;
                        continue;
                    }
                    selected.Add(new SelectedContact { Position = otherPosition, Radius = otherProxy.Radius });
                    var otherPose = Snapshot.Transforms[other];
                    var otherBody = Snapshot.Bodies[other];
                    if (profile) UnitProfile.Mass.Begin();
                    WorldEntityId otherId = new(member.Id);
                    float2 displacement = C3UnitSeparation.Displacement(original, body, id,
                        otherPose, otherBody, otherId, moving, otherMoving);
                    float2 partnerStep = C3UnitSeparation.Displacement(otherPose, otherBody, otherId,
                        original, body, id, otherMoving, moving);
                    if (profile) UnitProfile.Mass.End();
                    if (math.lengthsq(partnerStep) > 1e-10f)
                    {
                        if (profile) UnitProfile.Terrain.Begin();
                        float2 passable = C3NavigationMapQueries.ClampPush(ref Map.Value, DynamicTags,
                            otherPosition, partnerStep,
                            C3NavigationTraversalProfileResolver.Resolve(Traversals[other].Kind));
                        if (profile) UnitProfile.Terrain.End();
                        float fraction = math.saturate(math.dot(passable, partnerStep) / math.lengthsq(partnerStep));
                        if (fraction < 1)
                        {
                            otherBody.Movable = 0;
                            if (profile) UnitProfile.Mass.Begin();
                            float2 full = C3UnitSeparation.Displacement(original, body, id,
                                otherPose, otherBody, otherId, moving, otherMoving);
                            displacement = math.lerp(full, displacement, fraction);
                            if (profile) UnitProfile.Mass.End();
                        }
                    }
                    result.Displacement += displacement;
                    if (math.lengthsq(displacement) > 0) counts.Responses++;
                }
                if (profile) UnitProfile.Scan.End();
                if (moving && gridEntry.Member.Owner != C3UnitCollisionGrid.NoOwner &&
                    (selfProxy.Flags & ProxyUnplayable) == 0)
                    SelectContact(entity, gridEntry.Member.Owner, body.Radius,
                        original.Position.xz, facing, in neighbours);
                if (!result.Contact)
                {
                    // No physical overlap: no terrain setup or pose commit.
                    // Broadphase avoidance and self-only resets still commit.
                    // A truncated scan only finishes its bounded sweep; it is
                    // not kept awake by a collision response.
                    result.Dirty = Snapshot.Tick - started + 1 < (ulong)period;
                    Corrections[slot] = result;
                    Counts[threadIndex] = counts;
                    if (profile) UnitProfile.Solve.End();
                    return;
                }
                float length = math.length(result.Displacement);
                if (length > body.MaximumSeparationStep && length > 0)
                    result.Displacement *= body.MaximumSeparationStep / length;
                if (math.lengthsq(result.Displacement) > 1e-10f)
                {
                    if (profile) UnitProfile.Terrain.Begin();
                    var traversal = C3NavigationTraversalProfileResolver.Resolve(Traversals[entity].Kind);
                    result.Displacement = C3NavigationMapQueries.ClampPush(ref Map.Value, DynamicTags,
                        original.Position.xz, result.Displacement, traversal);
                    if (walls.Length != 0)
                        result.Displacement = ClampWallPush(in walls, original.Position.xz, result.Displacement,
                            body.Radius, traversal);
                    if (profile) UnitProfile.Terrain.End();
                }
                if (profile) UnitProfile.Residual.Begin();
                float2 candidate = original.Position.xz + result.Displacement;
                for (int i = 0; i < selected.Length; i++)
                {
                    SelectedContact contact = selected[i];
                    float contactRadius = body.Radius + contact.Radius - .00001f;
                    overlap |= math.distancesq(candidate, contact.Position) < contactRadius * contactRadius;
                }
                if (profile) UnitProfile.Residual.End();
                result.Dirty = math.lengthsq(result.Displacement) > 1e-10f || overlap ||
                    Snapshot.Tick - started + 1 < (ulong)period;
                Corrections[slot] = result;
                Counts[threadIndex] = counts;
                if (profile) UnitProfile.Solve.End();
            }
        }

        [BurstCompile]
        private struct CommitUnitsJob : IJobParallelForDefer
        {
            public bool ProfileDetails;
            [ReadOnly] public BlobAssetReference<C3CombatTerrainBlob> Ground;
            [ReadOnly] public NativeArray<Entity> Entities;
            [ReadOnly] public NativeArray<CollisionCorrection> Corrections;
            public CollisionSnapshot Snapshot;
            [NativeDisableParallelForRestriction] public ComponentLookup<C3UnitCollisionDirty> Dirty;
            [NativeDisableParallelForRestriction] public BufferLookup<C3PoseFacingRequest> Poses;
            [NativeDisableParallelForRestriction] public ComponentLookup<C3UnitAvoidanceState> Avoidance;
            public C3UnitFastAvoid FastAvoid;
            [ReadOnly] public NativeParallelHashMap<Entity, C3UnitSpatialIndex.C3UnitSpatialEntry> SpatialEntries;
            public NativeList<C3UnitSpatialIndex.C3UnitSpatialEntry>.ParallelWriter SpatialMoves;
            public NativeList<C3UnitCollisionGrid.Entry>.ParallelWriter GridMoves;
            public NativeList<Entity>.ParallelWriter PushedUnits;

            public void Execute(int index)
            {
                bool profile = ProfileDetails && (index & 63) == 0;
                if (profile) UnitProfile.Commit.Begin();
                if (profile) UnitProfile.Writes.Begin();
                Entity entity = Entities[index];
                C3UnitCollisionGrid.Entry gridEntry = Snapshot.Grid.Entries[entity];
                var result = Corrections[gridEntry.StateIndex];
                Dirty.SetComponentEnabled(entity, result.Dirty);
                var transform = Snapshot.Transforms[entity];
                var body = Snapshot.Bodies[entity];
                if (math.lengthsq(result.Displacement) > 1e-10f)
                {
                    float2 from = transform.Position.xz;
                    transform.Position.xz += result.Displacement;
                    if (Ground.IsCreated && FastAvoid.Traversals.TryGetComponent(entity, out var traversal))
                        C3UnitCollisionResolution.FollowSurface(ref transform.Position, from, traversal.Kind, ref Ground.Value,
                            ref FastAvoid.Map.Value);
                    Poses[entity].Add(new C3PoseFacingRequest { Position = transform.Position, SetPosition = 1 });
                    PushedUnits.AddNoResize(entity);
                    if (C3UnitSpatialGrid.TryMove(SpatialEntries, entity, transform.Position,
                        math.max(body.Radius, body.BroadphaseRadius), out var move)) SpatialMoves.AddNoResize(move);
                    var next = C3UnitCollisionGrid.Entry.At(entity, gridEntry.Member.Id, transform.Position.xz, gridEntry.Radius,
                        gridEntry.Member.Owner);
                    if (Snapshot.Grid.HasMoved(next)) GridMoves.AddNoResize(next);
                }
                if (profile) UnitProfile.Writes.End();
                if (Snapshot.Activities[entity].Kind == C3UnitActivityKind.Building)
                {
                    if (profile) UnitProfile.Commit.End();
                    return;
                }
                if (profile) UnitProfile.Avoid.Begin();
                bool moving = Snapshot.Activities[entity].Kind == C3UnitActivityKind.Navigating;
                var state = Avoidance[entity];
                float2 facing = C3UnitCollisionResolution.Facing(transform);
                // A terrain sidestep (C3UnitSystem) has no blocker object.
                if (FastAvoid.External.IsComponentEnabled(entity) &&
                    FastAvoid.External[entity].Blocker != Entity.Null)
                {
                    Entity blocker = FastAvoid.External[entity].Blocker;
                    if (!StillAvoiding(entity, blocker, body, transform.Position.xz))
                        FastAvoid.External.SetComponentEnabled(entity, false);
                }
                if (result.Contact || result.Stationary > 0 || result.Avoid != Entity.Null)
                {
                    bool stuck = moving && result.Stationary > 0 &&
                        math.distance(transform.Position.xz, state.PreviousPosition) < body.StuckMovementEpsilon &&
                        math.dot(facing, state.PreviousDirection) > body.StuckDirectionCosineThreshold;
                    state.CollideCounter = stuck ? state.CollideCounter + 1 : 0;
                    bool retry = state.CollideCounter > body.MaximumCollideCounter && result.Primary != Entity.Null &&
                        math.dot(facing, math.normalizesafe(Snapshot.Transforms[result.Primary].Position.xz - transform.Position.xz)) >
                        body.RetryDirectionCosineThreshold;
                    if (moving && (result.WallAvoid != Entity.Null || result.Avoid != Entity.Null) &&
                        (retry || !FastAvoid.External.IsComponentEnabled(entity)))
                    {
                        var original = Snapshot.Transforms[entity];
                        float2 direction = math.normalizesafe(transform.Position.xz - state.PreviousPosition, facing);
                        Entity wall = result.WallAvoid;
                        bool avoidedWall = wall != Entity.Null && Snapshot.TryWallBody(wall, out var wallBody) &&
                            FastAvoid.TryApply(entity, wall, original, Snapshot.Transforms[wall],
                                body, wallBody, direction, default, false);
                        if (!avoidedWall && result.Avoid != Entity.Null)
                        {
                            Entity blocker = result.Avoid;
                            var blockerPose = Snapshot.Transforms[blocker];
                            FastAvoid.TryApply(entity, blocker, original, blockerPose, body, Snapshot.Bodies[blocker],
                                direction, C3UnitCollisionResolution.Facing(blockerPose),
                                Snapshot.Activities[blocker].Kind == C3UnitActivityKind.Navigating);
                        }
                        if (retry) state.CollideCounter = 0;
                    }
                }
                else state.CollideCounter = 0;
                state.PreviousPosition = transform.Position.xz;
                state.PreviousDirection = facing;
                if (result.DestinationHeld)
                {
                    state.HeldDestination = result.HeldDestination;
                    state.HeldDestinationTick = Snapshot.Tick + 1;
                }
                Avoidance[entity] = state;
                if (profile) UnitProfile.Avoid.End();
                if (profile) UnitProfile.Commit.End();
            }

            private bool StillAvoiding(Entity entity, Entity blocker, C3UnitCollisionBody body, float2 position)
            {
                float2 original = Snapshot.Transforms[entity].Position.xz;
                float reach = math.max(body.Radius, body.BroadphaseRadius);
                if (Snapshot.TryWallBody(blocker, out var wall))
                {
                    reach += wall.BroadphaseRadius;
                    return math.distancesq(original, Snapshot.WallCenters[blocker]) < reach * reach;
                }
                if (!Snapshot.Grid.Entries.ContainsKey(blocker) ||
                    !Snapshot.Overlaps(blocker, original, reach, true, out _)) return false;
                float2 blockerPosition = Snapshot.Transforms[blocker].Position.xz;
                float blockerRadius = Snapshot.Bodies[blocker].Radius;
                bool beyondMovingLimit = Snapshot.Activities[blocker].Kind == C3UnitActivityKind.Navigating &&
                    math.distance(position, blockerPosition) > (body.Radius + blockerRadius) * body.MaximumAvoidDistanceFactor;
                return !beyondMovingLimit && !FastAvoid.ShipClear(entity, original, body.Radius, blockerPosition, blockerRadius);
            }
        }

        [BurstCompile]
        private struct CommitGridMovesJob : IJob
        {
            public C3UnitCollisionGrid Grid;
            public NativeList<C3UnitCollisionGrid.Entry> GridMoves;
            public void Execute()
            {
                foreach (var entry in GridMoves) Grid.Move(entry);
            }
        }
    }
}
