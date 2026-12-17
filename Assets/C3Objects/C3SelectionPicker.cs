// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;
using C3Presentation;
using C3Runtime;
using C3Terrain;
using C3World;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Rendering;
using Unity.Transforms;
using UnityEngine;
using C3Replication;

namespace C3Objects
{
    internal enum C3PickTargets
    {
        OwnObjects,
        AllObjects,
        Opponents,
        Resources,
        Mines,
        Cursor
    }

    internal sealed class C3SelectionPicker
    {
        private const float DefaultGameplayPriority = 0.5f;
        private const float OwnUnitGameplayPriority = 1f;
        private const float AttackableEnemyGameplayPriority = 7f;
        // A millimetre along the 1000 m cursor segment.
        private const float SameEntry = 0.000001f;
        private static readonly ProfilerMarker CursorPickMarker = new("C3.Selection.CursorPick");
        private static readonly ProfilerMarker ScreenPickMarker = new("C3.Selection.ScreenPick");
        private readonly C3GroundProjection projection;
        private readonly int interfacePlayerIndex;
        private readonly HashSet<Entity> cursorCandidates = new();
        private readonly List<Entity> occluders = new();
        private readonly List<int> occluderGrades = new();
        private readonly List<Crossing> crossed = new();
        private readonly HashSet<Entity> tiedWinners = new();
        private readonly Plane[] frustumPlanes = new Plane[6];

        public C3SelectionPicker(C3GroundProjection projection, int interfacePlayerIndex)
        {
            this.projection = projection;
            this.interfacePlayerIndex = interfacePlayerIndex;
        }

        // The object drawn in front under the cursor, among those the
        // targets admit with a positive priority: the ray against the
        // triangles each object draws (TryEnterDrawn). Objects met at once
        // (touching faces, fixtures' boxes) go to the better selection rank,
        // then the original's score, then query order. The original rays
        // its pick boxes and only scores: the object standing nearest the
        // cursor's ground point, over its priority, wins, so a unit behind a
        // building, or a roof, mast or sail, picks wrong.
        public bool PickUnderCursor(
            EntityManager entityManager,
            EntityQuery query,
            Camera camera,
            Vector2 screenPosition,
            C3PickTargets targets,
            List<Entity> result,
            Func<Entity, float>? cursorPriority = null,
            Func<Entity, int>? selectionRank = null,
            HashSet<Entity>? collected = null)
        {
            using var marker = CursorPickMarker.Auto();
            if (!camera.pixelRect.Contains(screenPosition))
            {
                return false;
            }

            Ray ray = camera.ScreenPointToRay(screenPosition);
            Vector3 endpoint = ray.GetPoint(1000f);
            // The terrain under the cursor marches the heightmap: only ties need it.
            float2? ground = null;
            float Score(float3 position, float priority)
            {
                ground ??= projection.TryProject(camera, screenPosition, out Vector3 projected)
                    ? new float2(projected.x, projected.z) : new float2(endpoint.x, endpoint.z);
                return (1f + math.distance(ground.Value, position.xz)) / priority;
            }
            Entity winner = Entity.Null;
            float nearest = float.PositiveInfinity, bestPriority = 0f;
            float3 bestPosition = float3.zero;
            int bestRank = int.MaxValue;
            // A caller that just collected under this cursor passes its set.
            HashSet<Entity> candidates = collected ?? cursorCandidates;
            if (collected == null)
                entityManager.World.GetOrCreateSystemManaged<C3SelectionSpatialIndexSystem>()
                    .CollectSegment(ray.origin, endpoint, cursorCandidates);
            CrossedByRay(entityManager, candidates, ray.origin, endpoint);
            tiedWinners.Clear();
            for (int index = 0; index < crossed.Count; index++)
            {
                Crossing crossing = crossed[index];
                // Crossings come front first: once one's bounds lie behind the
                // winner's triangles, so does everything after it.
                if (winner != Entity.Null && crossing.Entry > nearest + SameEntry) break;
                Entity entity = crossing.Entity;
                if (!query.Matches(entity) ||
                    !TryCreateCandidate(entityManager, entity, targets, out Candidate candidate) ||
                    candidate.Selectable.CollisionDetectionEnabled == 0)
                {
                    continue;
                }

                float priority = cursorPriority == null ? candidate.GameplayPriority : cursorPriority(entity);
                if (priority <= 0)
                {
                    continue;
                }
                // A unit's or ship's foot ring is met where it lies on the
                // ground, so whatever is drawn in front of it still wins.
                if (!TryEnterDrawn(entityManager, entity, candidate.DrawnBox, ray.origin, endpoint, out float drawn))
                    drawn = float.PositiveInfinity;
                // A building's floor counts too, the open ground between a
                // site's beams included, as the original's box picks it. The
                // pick box keeps to the footprint; the drawn box reaches up
                // to three times past it (towers, storehouses, mills).
                if (candidate.Selectable.Group == C3SelectionGroup.Building &&
                    candidate.RayBox.TryIntersectFloor(ray.origin, endpoint, out float floor))
                    drawn = math.min(drawn, floor);
                float entry = math.min(drawn, crossing.Ring);
                if (float.IsPositiveInfinity(entry))
                {
                    continue;
                }

                int rank = selectionRank?.Invoke(entity) ?? 0;
                if (entry > nearest + SameEntry || entry >= nearest - SameEntry && rank > bestRank) continue;
                if (entry >= nearest - SameEntry && rank == bestRank)
                {
                    float score = Score(candidate.Position, priority), bestScore = Score(bestPosition, bestPriority);
                    if (score > bestScore) continue;
                    if (score == bestScore)
                    {
                        tiedWinners.Add(entity);
                        continue;
                    }
                }
                (winner, nearest, bestRank, bestPriority, bestPosition) =
                    (entity, entry, rank, priority, candidate.Position);
                tiedWinners.Clear();
                tiedWinners.Add(entity);
            }

            // Preserve query-order tie breaking, independent of hash-grid traversal.
            if (tiedWinners.Count > 1)
            {
                using NativeArray<Entity> ordered = query.ToEntityArray(Allocator.Temp);
                foreach (Entity entity in ordered)
                {
                    if (!tiedWinners.Contains(entity)) continue;
                    winner = entity;
                    break;
                }
            }

            if (winner != Entity.Null)
            {
                result.Add(winner);
            }

            return true;
        }

        // Where along the segment the ray first meets a triangle drawn for
        // the entity, in the frame its parts are drawn in, skipping texels
        // blended parts (C3PickMeshes.IsSolid).
        // Objects without drawn parts (test fixtures) meet their fallback
        // box when there is one.
        internal static bool TryEnterDrawn(EntityManager entityManager, Entity entity,
            C3SelectionRayBox? fallback, float3 start, float3 end, out float entry)
        {
            entry = float.PositiveInfinity;
            EntitiesGraphicsSystem? graphics = entityManager.World.GetExistingSystemManaged<EntitiesGraphicsSystem>();
            // The world's replicas: their pick copies and animation clock.
            C3Presentation.C3ReplicaEntitiesGraphicsSystem? replicas =
                entityManager.World.GetExistingSystemManaged<C3Presentation.C3ReplicaEntitiesGraphicsSystem>();
            if (graphics == null || replicas?.Picks is not { } picks || !entityManager.HasBuffer<LinkedEntityGroup>(entity))
                return fallback?.TryIntersectSegment(start, end, out entry) ?? false;
            bool drawn = false;
            foreach (LinkedEntityGroup link in entityManager.GetBuffer<LinkedEntityGroup>(entity, true))
            {
                Entity part = link.Value;
                if (part == entity || !entityManager.HasComponent<C3RenderPart>(part) ||
                    !entityManager.IsComponentEnabled<MaterialMeshInfo>(part) ||
                    entityManager.HasComponent<DisableRendering>(part)) continue;
                drawn = true;
                // The box the renderer culls it by, through any frame, first.
                if (!C3PickMeshes.TryEnterBox(entityManager.GetComponentData<WorldRenderBounds>(part).Value,
                        start, end)) continue;
                MaterialMeshInfo info = entityManager.GetComponentData<MaterialMeshInfo>(part);
                if (graphics.GetMesh(info.MeshID) is not { } mesh ||
                    !C3PickMeshes.TryGet(mesh, out C3PickMeshes.Shape shape) ||
                    graphics.GetMaterial(info.MaterialID) is not { } material ||
                    !C3PickMeshes.IsSolid(material)) continue;
                float4x4 toMesh = math.inverse(entityManager.GetComponentData<LocalToWorld>(part).Value);
                float4 state = entityManager.HasComponent<C3AnimationState>(part)
                    ? entityManager.GetComponentData<C3AnimationState>(part).Value
                    : C3AnimationState.Initial.Value;
                // An affine map keeps where along the segment a hit lies.
                if (shape.TryIntersectSegment(picks, math.transform(toMesh, start), math.transform(toMesh, end),
                        state, replicas.AnimationSeconds, out float partEntry))
                    entry = math.min(entry, partEntry);
            }
            if (drawn) return entry != float.PositiveInfinity;
            return fallback?.TryIntersectSegment(start, end, out entry) ?? false;
        }

        // Most of what the index returns lies beside the ray. One Burst pass
        // over the candidates' drawn parts and foot rings keeps those whose
        // render bounds or ring the ray crosses, and those without parts,
        // before the candidate rules and the triangles.
        private void CrossedByRay(EntityManager entityManager, HashSet<Entity> collected, float3 start, float3 end)
        {
            crossed.Clear();
            using var candidates = new NativeList<Entity>(collected.Count, Allocator.TempJob);
            foreach (Entity entity in collected) candidates.Add(entity);
            using var through = new NativeList<Crossing>(collected.Count, Allocator.TempJob);
            var lookups = entityManager.World.GetOrCreateSystemManaged<C3SelectionSpatialIndexSystem>();
            // Rendering's jobs write the parts' bounds and draw state; the index
            // refresh before this has completed the poses and selectables.
            entityManager.CompleteDependencyBeforeRO<WorldRenderBounds>();
            entityManager.CompleteDependencyBeforeRO<MaterialMeshInfo>();
            entityManager.CompleteDependencyBeforeRO<DisableRendering>();
            entityManager.CompleteDependencyBeforeRO<LinkedEntityGroup>();
            entityManager.CompleteDependencyBeforeRO<C3RenderPart>();
            new CrossedJob
            {
                Candidates = candidates.AsArray(),
                Groups = lookups.GetBufferLookup<LinkedEntityGroup>(true),
                Parts = lookups.GetComponentLookup<C3RenderPart>(true),
                Meshes = lookups.GetComponentLookup<MaterialMeshInfo>(true),
                Hidden = lookups.GetComponentLookup<DisableRendering>(true),
                Bounds = lookups.GetComponentLookup<WorldRenderBounds>(true),
                Selectables = lookups.GetComponentLookup<C3Selectable>(true),
                Transforms = lookups.GetComponentLookup<LocalTransform>(true),
                Bindings = lookups.GetComponentLookup<C3EntitiesGraphicsBinding>(true),
                UnitRingSide = C3SelectionHighlightRenderer.UnitRingSideOf(entityManager.World),
                Start = start,
                End = end,
                Through = through
            }.Run();
            through.Sort();
            foreach (Crossing crossing in through) crossed.Add(crossing);
        }

        // The side of the ring C3SelectionHighlightRenderer draws under a
        // unit or ship, a ship's spanning its hull; buildings have none.
        private static float FootRingSide(in C3Selectable selectable, float unitRingSide) =>
            selectable.Group == C3SelectionGroup.Building || selectable.IsWall != 0 ? 0f :
            selectable.Group == C3SelectionGroup.Ship
                ? math.max(unitRingSide, 2f * math.cmax(selectable.LocalBoundsExtents.xz))
                : unitRingSide;

        // Where the ray first enters a candidate's drawn parts' render
        // bounds or meets its foot ring: its triangles lie no nearer.
        // Fixtures without parts enter at the start.
        private struct Crossing : IComparable<Crossing>
        {
            public Entity Entity;
            public float Entry;
            public float Ring;

            public int CompareTo(Crossing other) => Entry.CompareTo(other.Entry);
        }

        [BurstCompile(CompileSynchronously = true)]
        private struct CrossedJob : IJob
        {
            [ReadOnly] public NativeArray<Entity> Candidates;
            [ReadOnly] public BufferLookup<LinkedEntityGroup> Groups;
            [ReadOnly] public ComponentLookup<C3RenderPart> Parts;
            [ReadOnly] public ComponentLookup<MaterialMeshInfo> Meshes;
            [ReadOnly] public ComponentLookup<DisableRendering> Hidden;
            [ReadOnly] public ComponentLookup<WorldRenderBounds> Bounds;
            [ReadOnly] public ComponentLookup<C3Selectable> Selectables;
            [ReadOnly] public ComponentLookup<LocalTransform> Transforms;
            [ReadOnly] public ComponentLookup<C3EntitiesGraphicsBinding> Bindings;
            // Burst can't read C3SelectionHighlightRenderer's statics.
            public float UnitRingSide;
            public float3 Start, End;
            public NativeList<Crossing> Through;

            public void Execute()
            {
                foreach (Entity entity in Candidates)
                {
                    bool drawn = false;
                    float entry = float.PositiveInfinity;
                    if (Groups.TryGetBuffer(entity, out DynamicBuffer<LinkedEntityGroup> group))
                        foreach (LinkedEntityGroup link in group)
                        {
                            Entity part = link.Value;
                            if (part == entity || !Parts.HasComponent(part) || !Meshes.IsComponentEnabled(part) ||
                                Hidden.HasComponent(part) || !Bounds.HasComponent(part)) continue;
                            drawn = true;
                            if (C3PickMeshes.TryEnterBox(Bounds[part].Value, Start, End, out float partEntry))
                                entry = math.min(entry, partEntry);
                        }
                    float ring = drawn ? Ring(entity) : float.PositiveInfinity;
                    if (!drawn) entry = 0f;
                    entry = math.min(entry, ring);
                    if (entry != float.PositiveInfinity)
                        Through.Add(new Crossing { Entity = entity, Entry = entry, Ring = ring });
                }
            }

            // The ring C3SelectionHighlightRenderer draws under a unit or
            // ship: a disc on the ground at its feet, a ship's spanning its
            // hull. Where along the segment the ray meets it.
            private float Ring(Entity entity)
            {
                if (!Selectables.TryGetComponent(entity, out C3Selectable selectable) ||
                    !Transforms.TryGetComponent(entity, out LocalTransform transform))
                    return float.PositiveInfinity;
                float side = FootRingSide(selectable, UnitRingSide);
                if (side <= 0f) return float.PositiveInfinity;
                if (Bindings.TryGetComponent(entity, out C3EntitiesGraphicsBinding binding))
                    transform = binding.GroundedTransform(transform);
                float3 direction = End - Start;
                if (math.abs(direction.y) < 1e-6f) return float.PositiveInfinity;
                float along = (transform.Position.y - Start.y) / direction.y;
                if (along < 0f || along > 1f) return float.PositiveInfinity;
                float3 point = Start + direction * along;
                return math.distancesq(point.xz, transform.Position.xz) <= side * side * 0.25f
                    ? along : float.PositiveInfinity;
            }
        }

        // The objects whose bounds the cursor's ray may cross.
        internal void CollectUnderCursor(EntityManager entityManager, Camera camera, Vector2 screenPosition,
            HashSet<Entity> candidates, bool refreshed = false)
        {
            candidates.Clear();
            if (!camera.pixelRect.Contains(screenPosition)) return;
            Ray ray = camera.ScreenPointToRay(screenPosition);
            entityManager.World.GetOrCreateSystemManaged<C3SelectionSpatialIndexSystem>()
                .CollectSegment(ray.origin, ray.GetPoint(1000f), candidates, refreshed);
        }

        // Whether a cursor pick could still choose the entity, wherever it is.
        public bool IsPickable(EntityManager entityManager, EntityQuery query, Entity entity, C3PickTargets targets) =>
            entityManager.Exists(entity) && query.Matches(entity) &&
            TryCreateCandidate(entityManager, entity, targets, out Candidate candidate) &&
            candidate.Selectable.CollisionDetectionEnabled != 0;

        // The rectangle and on-screen type picks visit every selectable, so
        // they run over the query's chunks in Burst, in query order. With a
        // grade, the box keeps one grade (KeepSeenGrade).
        public bool PickRectangle(
            EntityManager entityManager,
            EntityQuery query,
            Camera camera,
            Vector2 first,
            Vector2 second,
            C3PickTargets targets,
            NativeList<Entity> result,
            C3SelectionSystem.SelectionGrades? grade = null)
        {
            // The terrain anchor can be offscreen after the camera moves.
            if (!projection.TryProject(camera, second, out _, beyondMap: true))
            {
                return false;
            }

            using var marker = ScreenPickMarker.Auto();
            var rectangle = new float4(
                Mathf.Min(first.x, second.x), Mathf.Min(first.y, second.y),
                Mathf.Max(first.x, second.x), Mathf.Max(first.y, second.y));
            // The hits' grades in hit order, and the best and worst.
            using var grades = new NativeList<int>(Allocator.TempJob);
            using var range = new NativeReference<int2>(Allocator.TempJob);
            Run(query, new ScreenPickJob
            {
                Rules = Rules(entityManager, targets),
                Definitions = entityManager.GetComponentTypeHandle<C3NationUnitIndex>(true),
                View = ScreenView.Of(camera),
                Rectangle = rectangle,
                Frustum = RectangleFrustum(camera, rectangle),
                Grading = grade != null,
                AllOwnersEqual = grade?.AllOwnersEqual ?? false,
                InspectionSlots = grade?.InspectionSlots ?? default,
                BoxSelection = grade?.BoxSelection ?? default
            }, result, grade != null ? occluders : null, grades, range);
            if (grade != null && occluders.Count > 0)
                KeepSeenGrade(entityManager, camera, rectangle, result, grade.Value, grades, range.Value);
            return true;
        }

        // The box keeps the best grade (lowest, the selection rank: own,
        // ally, foreign, each as units, ships, buildings) of which it sees
        // at least one object, and only that grade, hidden members too.
        // Seen means some point the box meets of it (its pick box's foot,
        // middle and top inside the box, else the box's point nearest its
        // middle) has no building or ship of a worse grade drawn in front.
        // When it sees nothing, it keeps the best grade.
        private void KeepSeenGrade(EntityManager entityManager, Camera camera, float4 rectangle,
            NativeList<Entity> result, C3SelectionSystem.SelectionGrades grade, NativeList<int> grades, int2 range)
        {
            int best = range.x;
            if (grades.Length == 0 || best == range.y) return;
            occluderGrades.Clear();
            int worstOccluder = int.MinValue;
            foreach (Entity occluder in occluders)
            {
                int occluderGrade = grade.Of(occluder);
                occluderGrades.Add(occluderGrade);
                worstOccluder = math.max(worstOccluder, occluderGrade);
            }

            // Nothing worse than the best grade can hide it.
            int seen = worstOccluder <= best ? best : int.MaxValue;
            // The hits this pick added follow what the result held before.
            int start = result.Length - grades.Length;
            for (int hit = 0; hit < grades.Length && seen != best; hit++)
                if (grades[hit] < seen && Seen(entityManager, camera, rectangle, result[start + hit], grades[hit]))
                    seen = grades[hit];
            new KeepGradeJob
            {
                Kept = seen == int.MaxValue ? best : seen, Start = start, Grades = grades.AsArray(), Result = result
            }.Run();
        }

        // Keeps the hits of one grade in order.
        [BurstCompile(CompileSynchronously = true)]
        private struct KeepGradeJob : IJob
        {
            public int Kept;
            public int Start;
            [ReadOnly] public NativeArray<int> Grades;
            public NativeList<Entity> Result;

            public void Execute()
            {
                int length = Start;
                for (int hit = 0; hit < Grades.Length; hit++)
                {
                    Entity entity = Result[Start + hit];
                    if (Grades[hit] == Kept) Result[length++] = entity;
                }
                Result.ResizeUninitialized(length);
            }
        }

        private bool Seen(EntityManager entityManager, Camera camera, float4 rectangle, Entity entity, int entityGrade)
        {
            C3Selectable selectable = entityManager.GetComponentData<C3Selectable>(entity);
            LocalTransform pose = Grounded(entityManager, entity);
            var points = new FixedList128Bytes<float3>();
            C3SelectionRayBox.Create(selectable, pose).EnclosingBox(out float3 center, out float3 extents);
            for (int level = -1; level <= 1; level++)
            {
                float3 point = center + new float3(0f, extents.y * level, 0f);
                Vector3 screen = camera.WorldToScreenPoint(point);
                if (screen.z > 0f && screen.x >= rectangle.x && screen.x <= rectangle.z &&
                    screen.y >= rectangle.y && screen.y <= rectangle.w) points.Add(point);
            }
            if (points.Length == 0)
            {
                Vector3 screen = camera.WorldToScreenPoint(center);
                if (screen.z <= 0f) return false;
                points.Add(camera.ScreenToWorldPoint(new Vector3(math.clamp(screen.x, rectangle.x, rectangle.z),
                    math.clamp(screen.y, rectangle.y, rectangle.w), screen.z)));
            }

            foreach (float3 point in points)
                if (!Hidden(entityManager, camera, entity, entityGrade, point)) return true;
            return false;
        }

        // Whether a worse grade's drawn triangles lie between the camera and
        // the point, more than a few centimetres before it. Fixtures without
        // drawn parts hide by their drawn box.
        private bool Hidden(EntityManager entityManager, Camera camera, Entity entity, int entityGrade, float3 point)
        {
            const float Margin = 0.05f;
            float3 start = camera.ScreenPointToRay(camera.WorldToScreenPoint(point)).origin;
            float length = math.distance(start, point);
            if (length <= Margin) return false;
            for (int index = 0; index < occluders.Count; index++)
            {
                Entity other = occluders[index];
                if (other == entity || occluderGrades[index] <= entityGrade) continue;
                C3SelectionRayBox drawn = C3SelectionRayBox.Drawn(
                    entityManager.GetComponentData<C3Selectable>(other), Grounded(entityManager, other));
                if (TryEnterDrawn(entityManager, other, drawn, start, point, out float entry) &&
                    entry * length < length - Margin) return true;
            }
            return false;
        }

        private static LocalTransform Grounded(EntityManager entityManager, Entity entity)
        {
            LocalTransform pose = entityManager.GetComponentData<LocalTransform>(entity);
            return entityManager.HasComponent<C3EntitiesGraphicsBinding>(entity)
                ? entityManager.GetComponentData<C3EntitiesGraphicsBinding>(entity).GroundedTransform(pose)
                : pose;
        }

        public void PickSameTypeOnScreen(
            EntityManager entityManager,
            EntityQuery query,
            Camera camera,
            C3Selectable target,
            C3PickTargets targets,
            NativeList<Entity> result)
        {
            using var marker = ScreenPickMarker.Auto();
            GeometryUtility.CalculateFrustumPlanes(camera, frustumPlanes);
            ScreenPickJob job = new()
            {
                Rules = Rules(entityManager, targets),
                Definitions = entityManager.GetComponentTypeHandle<C3NationUnitIndex>(true),
                SameType = true,
                CountryId = target.CountryId,
                TypeId = target.TypeId
            };
            foreach (Plane plane in frustumPlanes) job.Frustum.Add(new float4(plane.normal, plane.distance));
            Run(query, job, result);
        }

        // The four planes through the camera and the rectangle's edges,
        // normals inward (Gribb and Hartmann on the projection narrowed to
        // the rectangle).
        private static FixedList128Bytes<float4> RectangleFrustum(Camera camera, float4 rectangle)
        {
            Rect pixels = camera.pixelRect;
            float2 low = (rectangle.xy - (float2)pixels.min) / (float2)pixels.size * 2f - 1f;
            float2 high = (rectangle.zw - (float2)pixels.min) / (float2)pixels.size * 2f - 1f;
            float4x4 clip = math.mul((float4x4)camera.projectionMatrix, (float4x4)camera.worldToCameraMatrix);
            float4 x = new(clip.c0.x, clip.c1.x, clip.c2.x, clip.c3.x);
            float4 y = new(clip.c0.y, clip.c1.y, clip.c2.y, clip.c3.y);
            float4 w = new(clip.c0.w, clip.c1.w, clip.c2.w, clip.c3.w);
            var planes = new FixedList128Bytes<float4>();
            foreach (float4 plane in new[] { x - low.x * w, high.x * w - x, y - low.y * w, high.y * w - y })
                planes.Add(plane / math.length(plane.xyz));
            return planes;
        }

        // Tests every entity in parallel, then gathers the hits in query order.
        // With occluders, also the buildings and ships whose drawn hull
        // meets the rectangle, of any owner.
        private static void Run(EntityQuery query, ScreenPickJob job, NativeList<Entity> result,
            List<Entity>? occluders = null, NativeList<int> grades = default, NativeReference<int2> range = default)
        {
            using var noGrades = new NativeList<int>(0, Allocator.TempJob);
            using var noRange = new NativeReference<int2>(Allocator.TempJob);
            int count = query.CalculateEntityCountWithoutFiltering();
            using NativeArray<int> baseIndices = query.CalculateBaseEntityIndexArray(Allocator.TempJob);
            using NativeArray<Entity> hits = new(count, Allocator.TempJob);
            using NativeArray<int> hitGrades = new(job.Grading ? count : 0, Allocator.TempJob,
                NativeArrayOptions.UninitializedMemory);
            using var buildings = new NativeQueue<Entity>(Allocator.TempJob);
            job.BaseIndices = baseIndices;
            job.Hits = hits;
            job.HitGrades = hitGrades;
            job.CollectOccluders = occluders != null;
            job.Occluders = buildings.AsParallelWriter();
            using var gathered = new NativeList<Entity>(Allocator.TempJob);
            new GatherHitsJob
            {
                Hits = hits, HitGrades = hitGrades, Result = gathered,
                Grades = grades.IsCreated ? grades : noGrades, Range = range.IsCreated ? range : noRange
            }.Schedule(job.ScheduleParallel(query, default)).Complete();
            result.AddRange(gathered.AsArray());
            if (occluders == null) return;
            occluders.Clear();
            while (buildings.TryDequeue(out Entity building)) occluders.Add(building);
        }

        [BurstCompile(CompileSynchronously = true)]
        private struct GatherHitsJob : IJob
        {
            [ReadOnly] public NativeArray<Entity> Hits;
            [ReadOnly] public NativeArray<int> HitGrades;
            public NativeList<Entity> Result;
            public NativeList<int> Grades;
            public NativeReference<int2> Range;

            public void Execute()
            {
                var range = new int2(int.MaxValue, int.MinValue);
                bool grading = HitGrades.Length > 0;
                for (int index = 0; index < Hits.Length; index++)
                {
                    if (Hits[index] == Entity.Null) continue;
                    Result.Add(Hits[index]);
                    if (!grading) continue;
                    int grade = HitGrades[index];
                    Grades.Add(grade);
                    range = new int2(math.min(range.x, grade), math.max(range.y, grade));
                }
                Range.Value = range;
            }
        }

        public void PickSameTypeOnMap(EntityManager entities, EntityQuery query, C3Selectable type,
            C3PickTargets targets, NativeList<Entity> result) => Run(query, new ScreenPickJob
        {
            Rules = Rules(entities, targets), SameType = true, OnMap = true,
            CountryId = type.CountryId, TypeId = type.TypeId,
            Definitions = entities.GetComponentTypeHandle<C3NationUnitIndex>(true)
        }, result);

        public void PickHotkey(EntityManager entities, EntityQuery query, string action,
            BlobAssetReference<C3NationUnitCatalogBlob> catalog, NativeList<Entity> result) =>
            Run(query, new ScreenPickJob
            {
                Rules = Rules(entities, C3PickTargets.OwnObjects), OnMap = true,
                Filter = action switch
                {
                    "select:allunits" => 1, "select:militaryunits" => 2,
                    "select:allbuildings" => 3, "select:allships" => 4, "select:allpeasants" => 5,
                    _ => throw new ArgumentOutOfRangeException(nameof(action), action, null)
                },
                Definitions = entities.GetComponentTypeHandle<C3NationUnitIndex>(true), Catalog = catalog
            }, result);

        private CandidateRules Rules(EntityManager entityManager, C3PickTargets targets) => new()
        {
            Targets = targets is C3PickTargets.OwnObjects or C3PickTargets.AllObjects or C3PickTargets.Opponents
                ? targets
                : throw new ArgumentOutOfRangeException(nameof(targets), targets, null),
            InterfacePlayerIndex = interfacePlayerIndex,
            Entities = entityManager.GetEntityTypeHandle(),
            Transforms = entityManager.GetComponentTypeHandle<LocalTransform>(true),
            Bindings = entityManager.GetComponentTypeHandle<C3EntitiesGraphicsBinding>(true),
            Selectables = entityManager.GetComponentTypeHandle<C3Selectable>(true),
            MapObjects = entityManager.GetComponentTypeHandle<C3MapObject>(true),
            Owners = entityManager.GetComponentTypeHandle<C3Owner>(true),
            SlotOwners = entityManager.GetComponentTypeHandle<WorldEntityOwner>(true),
            Lives = entityManager.GetComponentTypeHandle<C3LifeState>(true),
            Combats = entityManager.GetComponentTypeHandle<C3ReplicaCombat>(true),
            Activities = entityManager.GetComponentTypeHandle<C3UnitActivity>(true),
            Births = entityManager.GetComponentTypeHandle<C3ReplicaProductionExitBirth>(true),
            Fog = Fog(entityManager)
        };

        // The original picks nothing the fog hides.
        private static C3ClientFogView Fog(EntityManager entityManager) =>
            entityManager.World.GetExistingSystemManaged<C3ClientFogSystem>()?.View ?? default;

        // Whether fog leaves the entity in view of the interface player, by
        // the rule picks follow: what the player owns always is. Something
        // without a place is no pick's concern and is left to the pick.
        public bool IsShown(EntityManager entityManager, Entity entity)
        {
            if (!entityManager.HasComponent<LocalTransform>(entity) ||
                entityManager.HasComponent<C3Owner>(entity) &&
                entityManager.GetComponentData<C3Owner>(entity).PlayerIndex == interfacePlayerIndex) return true;
            C3ClientFogView fog = Fog(entityManager);
            LocalTransform pose = Grounded(entityManager, entity);
            return entityManager.HasComponent<C3Selectable>(entity)
                ? Shown(fog, entityManager.GetComponentData<C3Selectable>(entity), pose)
                : fog.IsVisible(pose.Position.xz);
        }

        // Whatever the overlay lets through of the drawn model picks, so an
        // object at the fog's edge picks as soon as part of it shows.
        private static bool Shown(in C3ClientFogView fog, in C3Selectable selectable, in LocalTransform pose)
        {
            if (fog.IsVisible(pose.Position.xz)) return true;
            C3SelectionRayBox box = C3SelectionRayBox.Drawn(selectable, pose);
            float2 low = new(float.PositiveInfinity), high = new(float.NegativeInfinity);
            for (int corner = 0; corner < 8; corner++)
            {
                float2 point = box.Corner(corner).xz;
                low = math.min(low, point);
                high = math.max(high, point);
            }
            return fog.ShowsAny(low, high);
        }

        // TryCreateCandidate's owner and liveness rules, per chunk.
        private struct CandidateRules
        {
            public C3PickTargets Targets;
            public int InterfacePlayerIndex;
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public ComponentTypeHandle<LocalTransform> Transforms;
            [ReadOnly] public ComponentTypeHandle<C3EntitiesGraphicsBinding> Bindings;
            [ReadOnly] public ComponentTypeHandle<C3Selectable> Selectables;
            [ReadOnly] public ComponentTypeHandle<C3MapObject> MapObjects;
            [ReadOnly] public ComponentTypeHandle<C3Owner> Owners;
            [ReadOnly] public ComponentTypeHandle<WorldEntityOwner> SlotOwners;
            [ReadOnly] public ComponentTypeHandle<C3LifeState> Lives;
            [ReadOnly] public ComponentTypeHandle<C3ReplicaCombat> Combats;
            [ReadOnly] public ComponentTypeHandle<C3UnitActivity> Activities;
            [ReadOnly] public ComponentTypeHandle<C3ReplicaProductionExitBirth> Births;
            public C3ClientFogView Fog;

            public bool Accepts(in ArchetypeChunk chunk) =>
                chunk.Has(ref Transforms) && !chunk.Has(ref Births);

            public bool Accepts(int index, NativeArray<C3MapObject> mapObjects, NativeArray<C3Owner> owners,
                NativeArray<C3LifeState> lives)
            {
                if (mapObjects[index].IsPlayable == 0 || lives.IsCreated && !lives[index].IsAlive) return false;
                int owner = owners[index].PlayerIndex;
                return Targets switch
                {
                    C3PickTargets.OwnObjects => owner == InterfacePlayerIndex,
                    C3PickTargets.Opponents => owner != InterfacePlayerIndex,
                    _ => true
                };
            }
        }

        // Camera.WorldToScreenPoint as matrices, for Burst.
        private struct ScreenView
        {
            public float4x4 WorldToCamera;
            public float4x4 Projection;
            public float4 PixelRect;

            public static ScreenView Of(Camera camera)
            {
                Rect rect = camera.pixelRect;
                return new ScreenView
                {
                    WorldToCamera = camera.worldToCameraMatrix,
                    Projection = camera.projectionMatrix,
                    PixelRect = new float4(rect.x, rect.y, rect.width, rect.height)
                };
            }

            public float3 WorldToScreen(float3 point)
            {
                float4 view = math.mul(WorldToCamera, new float4(point, 1f));
                float4 clip = math.mul(Projection, view);
                float2 ndc = clip.xy / clip.w;
                return new float3(
                    PixelRect.x + (ndc.x + 1f) * 0.5f * PixelRect.z,
                    PixelRect.y + (ndc.y + 1f) * 0.5f * PixelRect.w,
                    -view.z);
            }
        }

        [BurstCompile(CompileSynchronously = true)]
        private struct ScreenPickJob : IJobChunk
        {
            public CandidateRules Rules;
            public ScreenView View;
            // Left, bottom, right, top in pixels.
            public float4 Rectangle;
            public bool SameType;
            public bool OnMap;
            public int Filter;
            [ReadOnly] public ComponentTypeHandle<C3NationUnitIndex> Definitions;
            [ReadOnly] public BlobAssetReference<C3NationUnitCatalogBlob> Catalog;
            public FixedString64Bytes CountryId;
            public FixedString128Bytes TypeId;
            public FixedList128Bytes<float4> Frustum;
            [ReadOnly] public NativeArray<int> BaseIndices;
            [NativeDisableParallelForRestriction] public NativeArray<Entity> Hits;
            public bool CollectOccluders;
            public NativeQueue<Entity>.ParallelWriter Occluders;
            // Box picks: each hit's grade (C3SelectionSystem.SelectionGrades).
            public bool Grading;
            public bool AllOwnersEqual;
            public C3ControlSet InspectionSlots;
            public C3BoxSelection BoxSelection;
            [NativeDisableParallelForRestriction] public NativeArray<int> HitGrades;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                if (!Rules.Accepts(chunk)) return;
                NativeArray<Entity> entities = chunk.GetNativeArray(Rules.Entities);
                NativeArray<LocalTransform> transforms = chunk.GetNativeArray(ref Rules.Transforms);
                NativeArray<C3EntitiesGraphicsBinding> bindings = chunk.GetNativeArray(ref Rules.Bindings);
                NativeArray<C3Selectable> selectables = chunk.GetNativeArray(ref Rules.Selectables);
                NativeArray<C3MapObject> mapObjects = chunk.GetNativeArray(ref Rules.MapObjects);
                NativeArray<C3Owner> owners = chunk.GetNativeArray(ref Rules.Owners);
                NativeArray<C3LifeState> lives = chunk.GetNativeArray(ref Rules.Lives);
                NativeArray<C3UnitActivity> activities = chunk.GetNativeArray(ref Rules.Activities);
                NativeArray<WorldEntityOwner> slotOwners = Grading ? chunk.GetNativeArray(ref Rules.SlotOwners) : default;
                NativeArray<C3ReplicaCombat> combats = Grading ? chunk.GetNativeArray(ref Rules.Combats) : default;
                NativeArray<C3NationUnitIndex> definitions = Filter == 0
                    ? default : chunk.GetNativeArray(ref Definitions);
                int first = BaseIndices[unfilteredChunkIndex];
                for (int index = 0; index < chunk.Count; index++)
                {
                    if (activities.IsCreated && activities[index].Kind is
                        C3UnitActivityKind.Interior or C3UnitActivityKind.LeavingInterior) continue;
                    C3Selectable selectable = selectables[index];
                    if (CollectOccluders && selectable.Group is C3SelectionGroup.Building or C3SelectionGroup.Ship)
                    {
                        LocalTransform pose = transforms[index];
                        if (bindings.IsCreated) pose = bindings[index].GroundedTransform(pose);
                        if (OverlapsRectangle(C3SelectionRayBox.Drawn(selectable, pose)))
                            Occluders.Enqueue(entities[index]);
                    }
                    if (!Rules.Accepts(index, mapObjects, owners, lives) ||
                        SameType && (selectable.CollisionDetectionEnabled == 0 ||
                            !selectable.CountryId.Equals(CountryId) || !selectable.TypeId.Equals(TypeId)) ||
                        owners[index].PlayerIndex != Rules.InterfacePlayerIndex &&
                        !Shown(Rules.Fog, selectable, transforms[index]))
                        continue;
                    if (Filter != 0)
                    {
                        bool peasant = definitions.IsCreated && definitions[index].IsResolved &&
                            Catalog.Value.DefinitionAt(definitions[index].BlobArrayIndex).Usage == C3ObjectUsage.Peasant;
                        bool matches = Filter switch
                        {
                            1 => selectable.Group != C3SelectionGroup.Building,
                            2 => selectable.Group != C3SelectionGroup.Building && !peasant,
                            3 => selectable.Group == C3SelectionGroup.Building,
                            4 => selectable.Group == C3SelectionGroup.Ship,
                            5 => peasant,
                            _ => false
                        };
                        if (!matches) continue;
                    }
                    LocalTransform transform = transforms[index];
                    if (bindings.IsCreated) transform = bindings[index].GroundedTransform(transform);
                    if (OnMap)
                    {
                        Hits[first + index] = entities[index];
                        continue;
                    }
                    // A sphere around the pick box against the rectangle's
                    // planes first: most of the map lies outside them.
                    if (!SameType && selectable.UsesCustomRayTransform == 0 &&
                        !InFrustum(transform.Position, Reach(selectable) * transform.Scale)) continue;
                    C3SelectionRayBox box = C3SelectionRayBox.Create(selectable, transform);
                    if (SameType)
                    {
                        box.EnclosingBox(out float3 center, out float3 extents);
                        if (InFrustum(center, extents)) Hits[first + index] = entities[index];
                    }
                    else if (OverlapsRectangle(box)) Hit(first + index, entities[index], selectable, owners[index], slotOwners, combats, index);
                }
            }

            private void Hit(int at, Entity entity, in C3Selectable selectable, C3Owner owner,
                NativeArray<WorldEntityOwner> slotOwners, NativeArray<C3ReplicaCombat> combats, int index)
            {
                Hits[at] = entity;
                if (Grading)
                    HitGrades[at] = C3SelectionSystem.SelectionGrades.Of(selectable.Group,
                        AllOwnersEqual || owner.PlayerIndex == C3SelectionSystem.InterfacePlayerIndex,
                        slotOwners.IsCreated && InspectionSlots.Contains(slotOwners[index].SlotId), BoxSelection,
                        combats.IsCreated && combats[index].Guarding);
            }

            // As the original tests a box against a screen rectangle: the
            // pick box's eight corners on screen, their bounds against the
            // rectangle, then the outline they draw, so a tilted box's empty
            // screen corners take nothing.
            private bool OverlapsRectangle(in C3SelectionRayBox box)
            {
                var points = new FixedList128Bytes<float2>();
                float4 bounds = new(float.PositiveInfinity, float.PositiveInfinity,
                    float.NegativeInfinity, float.NegativeInfinity);
                for (int corner = 0; corner < 8; corner++)
                {
                    float3 point = View.WorldToScreen(box.Corner(corner));
                    if (point.z <= 0f) return false;
                    points.Add(point.xy);
                    bounds = new float4(math.min(bounds.xy, point.xy), math.max(bounds.zw, point.xy));
                }

                if (Rectangle.z <= bounds.x || Rectangle.x >= bounds.z ||
                    Rectangle.w <= bounds.y || Rectangle.y >= bounds.w) return false;
                if (math.all(Rectangle.xy <= bounds.xy) && math.all(Rectangle.zw >= bounds.zw)) return true;
                // The outline is the corners' convex hull: overlapping bounds
                // still part when a hull edge has the whole rectangle outside.
                FixedList128Bytes<float2> hull = Hull(points);
                for (int index = 0; index < hull.Length; index++)
                {
                    float2 from = hull[index], to = hull[(index + 1) % hull.Length];
                    float2 normal = new(to.y - from.y, from.x - to.x);
                    float limit = math.dot(normal, from);
                    if (math.dot(normal, Rectangle.xy) > limit && math.dot(normal, Rectangle.zy) > limit &&
                        math.dot(normal, Rectangle.zw) > limit && math.dot(normal, Rectangle.xw) > limit)
                        return false;
                }
                return true;
            }

            // Andrew's monotone chain, counter-clockwise.
            private static FixedList128Bytes<float2> Hull(FixedList128Bytes<float2> points)
            {
                for (int index = 1; index < points.Length; index++)
                    for (int other = index; other > 0 && (points[other].x < points[other - 1].x ||
                             points[other].x == points[other - 1].x && points[other].y < points[other - 1].y); other--)
                        (points[other], points[other - 1]) = (points[other - 1], points[other]);
                var hull = new FixedList128Bytes<float2>();
                for (int pass = 0; pass < 2; pass++)
                {
                    int start = hull.Length;
                    for (int step = 0; step < points.Length; step++)
                    {
                        float2 point = points[pass == 0 ? step : points.Length - 1 - step];
                        while (hull.Length >= start + 2 &&
                               Cross(hull[hull.Length - 2], hull[hull.Length - 1], point) <= 0f)
                            hull.RemoveAt(hull.Length - 1);
                        hull.Add(point);
                    }
                    hull.RemoveAt(hull.Length - 1);
                }
                return hull;
            }

            private static float Cross(float2 origin, float2 first, float2 second) =>
                (first.x - origin.x) * (second.y - origin.y) - (first.y - origin.y) * (second.x - origin.x);

            // How far the untransformed pick box reaches from the origin.
            private static float Reach(in C3Selectable selectable) => selectable.UsesCustomRayBounds != 0
                ? math.max(math.length(selectable.CustomRayBoundsMinimum), math.length(selectable.CustomRayBoundsMaximum))
                : math.length(selectable.LocalBoundsCenter) + math.length(selectable.LocalBoundsExtents);

            private bool InFrustum(float3 center, float radius)
            {
                for (int index = 0; index < Frustum.Length; index++)
                    if (math.dot(Frustum[index].xyz, center) + Frustum[index].w < -radius) return false;
                return true;
            }

            // GeometryUtility.TestPlanesAABB: outside when the box lies wholly
            // behind any plane.
            private bool InFrustum(float3 center, float3 extents)
            {
                for (int index = 0; index < Frustum.Length; index++)
                {
                    float4 plane = Frustum[index];
                    float reach = math.dot(extents, math.abs(plane.xyz));
                    if (math.dot(plane.xyz, center) + plane.w + reach < 0f) return false;
                }

                return true;
            }
        }

        private bool TryCreateCandidate(
            EntityManager entityManager,
            Entity entity,
            C3PickTargets targets,
            out Candidate candidate)
        {
            candidate = default;
            if (!entityManager.HasComponent<LocalTransform>(entity) ||
                entityManager.HasComponent<C3UnitActivity>(entity) &&
                entityManager.GetComponentData<C3UnitActivity>(entity).Kind is
                    C3UnitActivityKind.Interior or C3UnitActivityKind.LeavingInterior)
            {
                return false;
            }

            float gameplayPriority = DefaultGameplayPriority;
            if (targets == C3PickTargets.Resources ||
                targets == C3PickTargets.Cursor && entityManager.HasComponent<C3SurfaceResource>(entity))
            {
                if (!entityManager.GetComponentData<C3SurfaceResource>(entity).IsAvailable)
                {
                    return false;
                }
            }
            else
            {
                if (entityManager.HasComponent<C3ReplicaProductionExitBirth>(entity) ||
                    !entityManager.HasComponent<C3Selected>(entity) ||
                    entityManager.GetComponentData<C3MapObject>(entity).IsPlayable == 0 ||
                    entityManager.HasComponent<C3LifeState>(entity) &&
                    !entityManager.GetComponentData<C3LifeState>(entity).IsAlive)
                {
                    return false;
                }

                int owner = entityManager.GetComponentData<C3Owner>(entity).PlayerIndex;
                bool ownerAllowed = targets switch
                {
                    C3PickTargets.OwnObjects or C3PickTargets.Mines => owner == interfacePlayerIndex,
                    C3PickTargets.AllObjects or C3PickTargets.Cursor => true,
                    C3PickTargets.Opponents => owner != interfacePlayerIndex,
                    _ => throw new ArgumentOutOfRangeException(nameof(targets), targets, null)
                };
                if (!ownerAllowed)
                {
                    return false;
                }

                if (targets == C3PickTargets.Mines)
                {
                    C3ConstructionSite site = entityManager.GetComponentData<C3ConstructionSite>(entity);
                    if (site.Status != C3ConstructionStatus.Complete || site.BoundDepositEntityId == 0)
                    {
                        return false;
                    }
                }

                bool ownUnit = owner == interfacePlayerIndex && entityManager.HasComponent<C3Unit>(entity);
                bool attackableEnemy = owner != interfacePlayerIndex &&
                    entityManager.HasComponent<C3Health>(entity) &&
                    entityManager.GetComponentData<C3Health>(entity).CurrentHitPoints > 0;
                gameplayPriority = ownUnit ? OwnUnitGameplayPriority :
                    attackableEnemy ? AttackableEnemyGameplayPriority : DefaultGameplayPriority;
            }

            C3Selectable selectable = entityManager.GetComponentData<C3Selectable>(entity);
            LocalTransform transform = entityManager.GetComponentData<LocalTransform>(entity);
            if (entityManager.HasComponent<C3EntitiesGraphicsBinding>(entity))
            {
                C3EntitiesGraphicsBinding binding = entityManager.GetComponentData<C3EntitiesGraphicsBinding>(entity);
                transform = binding.GroundedTransform(transform);
            }
            if ((!entityManager.HasComponent<C3Owner>(entity) ||
                    entityManager.GetComponentData<C3Owner>(entity).PlayerIndex != interfacePlayerIndex) &&
                !Shown(Fog(entityManager), selectable, transform))
            {
                return false;
            }

            candidate = new Candidate(selectable, transform, gameplayPriority);
            return true;
        }

        private readonly struct Candidate
        {
            public Candidate(C3Selectable selectable, LocalTransform transform, float gameplayPriority)
            {
                Selectable = selectable;
                Transform = transform;
                GameplayPriority = gameplayPriority;
            }

            public C3Selectable Selectable { get; }
            public LocalTransform Transform { get; }
            public float3 Position => Transform.Position;
            public C3SelectionRayBox RayBox => C3SelectionRayBox.Create(Selectable, Transform);
            public C3SelectionRayBox DrawnBox => C3SelectionRayBox.Drawn(Selectable, Transform);
            public float GameplayPriority { get; }
        }

    }

}
