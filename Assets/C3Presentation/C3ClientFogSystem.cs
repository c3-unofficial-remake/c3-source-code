// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;
using C3World;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Transforms;
using UnityEngine;
using C3Replication;

namespace C3Presentation
{
    // What the local player's fog shows: the original's one-unit grid with the
    // original's sight rule, stamped by its own and allied replicas.
    // Presentation only: the server decides what the client receives (a
    // superset), this decides what it draws and lets the player pick.
    //
    // Sources restamp only when their cell, radius or group changes, checked
    // every UpdateSeconds and only in chunks that changed. Each cell keeps
    // the original's fade state: the alpha it fades from, the alpha it fades
    // to and when it started, in a structured buffer of which only the
    // changed stretch of each row is uploaded. The tone pass fades and
    // reconstructs the overlay per pixel from the shared fade clock.
    [DisableAutoCreation]
    [UpdateInGroup(typeof(PresentationSystemGroup))]
    [UpdateAfter(typeof(Unity.Rendering.UpdatePresentationSystemGroup))]
    [UpdateAfter(typeof(C3Objects.C3SelectionSystem))]
    [UpdateBefore(typeof(Unity.Rendering.EntitiesGraphicsSystem))]
    public partial class C3ClientFogSystem : SystemBase
    {
        // The original recomputes in phases (a source fill, a row sweep, a
        // column sweep) and publishes at the next fill, a few frames per
        // cycle; twenty updates a second keep a moving source about as far
        // behind.
        private const float UpdateSeconds = 0.05f;
        // The original's grid has one cell per world unit.
        private const int FogCellSize = 1;
        // A switch of the viewed player cross-fades the whole view this fast.
        private const float SwitchSeconds = 0.3f;
        private static readonly ProfilerMarker UpdateMarker = new("C3.Presentation.Fog");
        private static readonly int CellsId = Shader.PropertyToID("_C3FogCells");
        private static readonly int GridId = Shader.PropertyToID("_C3FogGrid");
        private static readonly int MarginId = Shader.PropertyToID("_C3FogMargin");
        internal static readonly int EnabledId = Shader.PropertyToID("_C3FogEnabled");
        // The map is drawn: fog is forced past its edge even when the fog of
        // war is not (a reveal, a spectator, a replay).
        private static readonly int EdgeId = Shader.PropertyToID("_C3FogEdge");
        private static readonly int SecondsId = Shader.PropertyToID("_C3FogSeconds");
        private static readonly int SwitchId = Shader.PropertyToID("_C3FogSwitch");

        private C3VisionGrid grid;
        private NativeArray<byte> ownBySlot;
        private NativeArray<int> diskByDefinition;
        // Per cell: x, when its fade started on the fog clock;
        // y, the alpha it fades from plus 2 when it fades to fog (alpha 1).
        // Cells re-targeted by a switch start at its time and fade faster.
        private NativeArray<float2> cells;
        private float switchTime = -1e9f;
        private C3AtmosphereClock fades;
        private float frameTime;
        private float FadeTime => (float)fades.Seconds;

        // The viewed player changed: the cells keep drawing the old view until
        // the new one is stamped, then cross-fade to it.
        private bool switching;
        // Changed stretch of each row since the last upload; untouched rows
        // start at int.MaxValue.
        private NativeArray<int2> changedRows;
        private NativeList<int> changedRowList;
        private GraphicsBuffer? buffer;
        // Replicas were created, destroyed or moved between chunks since.
        private int ownerOrder = -1;
        private NativeParallelHashMap<Entity, Source> sources;
        private NativeList<Placement> placements;
        private NativeList<C3VisionFlip> flips;
        private NativeList<Entity> vanished;
        private EntityQuery replicas;
        private EntityQuery outOfInterest;
        private C3ClientReplicationReceiveSystem? receive;
        // A watched player's group that researched the balloon sees the whole
        // map, as the server's view of that player does (C3ResearchSystem sets
        // C3VisionTeam.Revealed on it). Research replicates to spectators and
        // replays, and a seek restores it.
        private bool watchedRevealed;
        private float nextRevealCheck;
        private float nextUpdate;
        private uint version;
        private bool active;
        private bool editing;
        private bool EditorMode => SystemAPI.TryGetSingleton(out C3MatchTime time) && time.IsEditing != 0;
        // The sight the grid was built for; a spectator changes it.
        private C3ControlSet sight;
        private bool showsFog;
        private bool hidesFog;
        private readonly List<(float2 Center, int Radius)> missionReveals = new();

        public void SetMissionReveals(IReadOnlyList<C3MissionRevealView> reveals)
        {
            int count = reveals?.Count ?? 0;
            bool changed = count != missionReveals.Count;
            if (!changed)
            {
                for (int i = 0; i < count; i++)
                {
                    int r = math.max(1, (int)math.ceil(reveals![i].Radius));
                    if (!math.all(missionReveals[i].Center == reveals[i].Center) || missionReveals[i].Radius != r)
                    {
                        changed = true;
                        break;
                    }
                }
            }
            if (!changed) return;

            missionReveals.Clear();
            for (int i = 0; i < count; i++)
            {
                int r = math.max(1, (int)math.ceil(reveals![i].Radius));
                missionReveals.Add((reveals[i].Center, r));
            }

            if (grid.IsCreated && active)
            {
                ReleaseGrid();
                switching = true;
                RaiseChanged();
            }
        }

        // Raised after the view changed.
        public event Action? Changed;

        // Counts the view's changes, the grid's creation included, so a
        // caller holding an answer about what fog shows knows to ask again.
        public int Changes { get; private set; }

        private void RaiseChanged()
        {
            Changes++;
            Changed?.Invoke();
        }

        // False when the local player sees everything: a spectator, or a
        // group with a balloon once the server reveals the map.
        public bool Active => active;

        // False until the snapshot is in: whether fog applies, and what it
        // hides, is not known yet.
        public bool Ready => grid.IsCreated;

        // One byte per fog cell: 1 where the player sees, 0 in fog;
        // row-major from the grid's -X,-Z corner, which lies past the map's by
        // the farthest sight. Empty until the view is known.
        public NativeArray<byte> Pixels => grid.IsCreated ? grid.Visible : default;
        public int CellSize => grid.CellSize;
        public int Columns => grid.Columns;
        public int Rows => grid.Rows;
        // World XZ of the corner of the first cell.
        public float2 Origin => grid.Origin;
        // The cells that flipped in the update that raised Changed.
        public NativeArray<C3VisionFlip> Flips => flips.AsArray();

        protected override void OnCreate()
        {
            replicas = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityOwner, C3NationUnitIndex, LocalTransform>()
                .Build(this);
            outOfInterest = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3ReplicaOutOfInterest>()
                .Build(this);
            sources = new NativeParallelHashMap<Entity, Source>(256, Allocator.Persistent);
            placements = new NativeList<Placement>(Allocator.Persistent);
            flips = new NativeList<C3VisionFlip>(Allocator.Persistent);
            vanished = new NativeList<Entity>(Allocator.Persistent);
            changedRowList = new NativeList<int>(Allocator.Persistent);
        }

        // By entity, not by query: a kept building takes its rendered parts
        // (LinkedEntityGroup) with it, which the query does not match.
        private void DestroyOutOfInterest()
        {
            using NativeArray<Entity> kept = outOfInterest.ToEntityArray(Allocator.Temp);
            EntityManager.DestroyEntity(kept);
        }

        protected override void OnDestroy()
        {
            if (receive != null) receive.KeepsBuildingsOutOfInterest = false;
            DestroyOutOfInterest();
            Shader.SetGlobalFloat(EdgeId, 0f);
            ReleaseGrid();
            ReleaseCells();
            changedRowList.Dispose();
            sources.Dispose();
            placements.Dispose();
            flips.Dispose();
            vanished.Dispose();
        }

        // The cells and their buffer outlive the grid across a switch.
        private void ReleaseGrid()
        {
            // A different country's new grid needs sight stamped immediately.
            nextUpdate = 0;
            version = 0;
            grid.Dispose();
            grid = default;
            if (ownBySlot.IsCreated) ownBySlot.Dispose();
            if (diskByDefinition.IsCreated) diskByDefinition.Dispose();
            if (changedRows.IsCreated) changedRows.Dispose();
            changedRowList.Clear();
            sources.Clear();
            ownerOrder = -1;
        }

        private void ReleaseCells()
        {
            Shader.SetGlobalFloat(EnabledId, 0f);
            Shader.SetGlobalBuffer(CellsId, (GraphicsBuffer)null);
            if (cells.IsCreated) cells.Dispose();
            buffer?.Release();
            buffer = null;
        }

        // An offline scenario, which draws nothing, steps its own clock.
        internal Func<float>? Clock { get; set; }

        // Queries supply a frame timestamp. The grid and the shader both
        // measure fades from the presented instant of the last stamp.
        private float FadeAt(float time) => FadeTime + (time - frameTime);

        // The overlay alpha of a position's cell at a time, fades included.
        public float AlphaAt(float2 position, float time) =>
            active && grid.IsCreated && cells.IsCreated ? CellAlpha(cells[grid.CellOf(position)], FadeAt(time), switchTime) : 0f;

        // Fog hides a position unless the player sees it; with fog off
        // everything is visible.
        public bool IsVisible(float2 position) =>
            !active || !grid.IsCreated || grid.Visible[grid.CellOf(position)] != 0;

        // The same test for jobs.
        public C3ClientFogView View => new()
        {
            Pixels = active && grid.IsCreated ? grid.Visible : default,
            Origin = grid.Origin,
            CellSize = grid.CellSize,
            Columns = grid.Columns,
            Rows = grid.Rows
        };

        // A cell's overlay alpha at a time (TOSWFOWRender.BuildMesh with the
        // stock LerpFactor 1): linear over one second from the alpha it had
        // when its visibility changed to 0 (seen) or 1 (fog). C3Tone.shader
        // does the same.
        public static float CellAlpha(float2 cell, float time, float switchTime = -1e9f)
        {
            float target = cell.y >= 1.5f ? 1f : 0f;
            float from = cell.y - 2f * target;
            float t = math.saturate((time - cell.x) * (cell.x == switchTime ? 1f / SwitchSeconds : 1f));
            return math.clamp(math.lerp(from, target, t), math.min(from, target), math.max(from, target));
        }

        // The original's overlay inside one cell: nine vertices, the cell's
        // alpha at the centre, the mean of two cells at each edge midpoint and
        // of four at each corner, and eight triangles fanned from the centre,
        // interpolated linearly. alphas[x + 1, z + 1] is the cell (x, z) away;
        // local is the point's position in the cell, 0 to 1 on each axis.
        // C3Tone.shader does the same.
        public static float OverlayAlpha(float3x3 alphas, float2 local)
        {
            float2 offset = local - 0.5f;
            int2 side = new(offset.x >= 0f ? 2 : 0, offset.y >= 0f ? 2 : 0);
            float centre = alphas[1][1];
            float alongX = alphas[side.x][1];
            float alongZ = alphas[1][side.y];
            float diagonal = alphas[side.x][side.y];
            float edgeX = 0.5f * (centre + alongX);
            float edgeZ = 0.5f * (centre + alongZ);
            float corner = 0.25f * (centre + alongX + alongZ + diagonal);
            float2 distance = math.abs(offset);
            return distance.x >= distance.y
                ? centre * (1f - 2f * distance.x) + edgeX * 2f * (distance.x - distance.y) + corner * 2f * distance.y
                : centre * (1f - 2f * distance.y) + edgeZ * 2f * (distance.y - distance.x) + corner * 2f * distance.x;
        }

        protected override void OnUpdate()
        {
            float frame = Clock?.Invoke() ?? UnityEngine.Time.time;
            bool replicaTime = SystemAPI.TryGetSingleton(out C3ReplicaClock replica) && replica.TicksPerSecond > 0;
            bool paused = SystemAPI.TryGetSingleton(out C3MatchTime match) && match.IsPaused != 0;
            // A spectator can still change views while paused.
            float before = FadeTime;
            fades.Advance(Clock == null && replicaTime ? replica.PresentedSeconds : frame,
                paused ? math.max(0f, frame - frameTime) : 0f);
            frameTime = frame;
            if (FadeTime < before)
            {
                // A rewind or the end of a paused view switch must not leave
                // the refresh deadline or any fade stamped in the future.
                nextRevealCheck = nextUpdate = 0f;
                if (cells.IsCreated)
                {
                    float shift = FadeTime - before;
                    for (int i = 0; i < cells.Length; i++)
                    {
                        float2 cell = cells[i];
                        cell.x += shift;
                        cells[i] = cell;
                    }
                    switchTime += shift;
                    buffer!.SetData(cells);
                    Shader.SetGlobalFloat(SwitchId, switchTime);
                }
            }
            Shader.SetGlobalFloat(SecondsId, FadeTime);

            if (grid.IsCreated && editing != EditorMode)
            {
                ReleaseGrid();
                switching = true;
                RaiseChanged();
            }
            if (grid.IsCreated && SystemAPI.TryGetSingleton(out C3LocalPlayer local) &&
                (local.Sight != sight || local.ShowsFog != showsFog || local.HidesFog != hidesFog))
            {
                ReleaseGrid();
                switching = true;
                RaiseChanged();
            }
            // The balloon researched, or a seek back before it.
            if (grid.IsCreated && FadeTime >= nextRevealCheck)
            {
                nextRevealCheck = FadeTime + SwitchSeconds;
                if (WatchingPlayer() && WatchedRevealed() != watchedRevealed)
                {
                    ReleaseGrid();
                    switching = true;
                    RaiseChanged();
                }
            }
            // The server granted the whole map, or took it back. Fog turned
            // off hides it either way.
            if (grid.IsCreated && !editing && !hidesFog && !sight.IsEmpty && !WatchingPlayer() &&
                active == SystemAPI.HasSingleton<C3ClientFogRevealed>())
            {
                ReleaseGrid();
                switching = true;
                RaiseChanged();
            }
            // The new view is announced even when nothing in it is seen: a
            // player with no units yet has no flips to announce it later.
            if (!grid.IsCreated)
            {
                if (!Initialize()) return;
                RaiseChanged();
            }
            receive ??= World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>();
            if (receive != null) receive.KeepsBuildingsOutOfInterest = active;
            if (!active && !outOfInterest.IsEmpty) DestroyOutOfInterest();
            if (!active || FadeTime < nextUpdate) return;
            nextUpdate = FadeTime + UpdateSeconds;
            ReleaseCovered();
            using var profile = UpdateMarker.Auto();
            EntityManager.CompleteDependencyBeforeRO<LocalTransform>();
            EntityManager.CompleteDependencyBeforeRO<WorldEntityOwner>();
            EntityManager.CompleteDependencyBeforeRO<C3LifeState>();
            EntityManager.CompleteDependencyBeforeRO<C3ConstructionSite>();
            EntityManager.CompleteDependencyBeforeRO<C3UnitActivity>();
            placements.Clear();
            placements.Capacity = math.max(placements.Capacity, replicas.CalculateEntityCount());
            new DetectSources
            {
                Entities = GetEntityTypeHandle(),
                Transforms = GetComponentTypeHandle<LocalTransform>(true),
                Owners = GetComponentTypeHandle<WorldEntityOwner>(true),
                Definitions = GetComponentTypeHandle<C3NationUnitIndex>(true),
                Lives = GetComponentTypeHandle<C3LifeState>(true),
                Sites = GetComponentTypeHandle<C3ConstructionSite>(true),
                Activities = GetComponentTypeHandle<C3UnitActivity>(true),
                Grid = grid,
                OwnBySlot = ownBySlot,
                DiskByDefinition = diskByDefinition,
                Sources = sources,
                Version = version,
                Placements = placements
            }.Run(replicas);
            flips.Clear();
            // Only a structural change can take a replica away.
            int order = EntityManager.GetComponentOrderVersion<WorldEntityOwner>();
            new ApplySources
            {
                Grid = grid,
                Sources = sources,
                Placements = placements,
                Mask = replicas.GetEntityQueryMask(),
                FindVanished = order != ownerOrder,
                Vanished = vanished,
                Flips = flips,
                Cells = cells,
                ChangedRows = changedRows,
                ChangedRowList = changedRowList,
                Time = FadeTime,
                SwitchTime = switchTime
            }.Run();
            ownerOrder = order;
            version = EntityManager.GlobalSystemVersion;
            if (switching)
            {
                switching = false;
                new Retarget
                {
                    Visible = grid.Visible,
                    Cells = cells,
                    Time = FadeTime,
                    SwitchTime = switchTime
                }.Run();
                switchTime = FadeTime;
                Shader.SetGlobalFloat(SwitchId, switchTime);
                foreach (int row in changedRowList) changedRows[row] = new int2(int.MaxValue, int.MinValue);
                changedRowList.Clear();
                buffer!.SetData(cells);
                RaiseChanged();
                return;
            }
            if (flips.Length == 0) return;
            Upload();
            RaiseChanged();
        }

        // Buildings that left interest go once the fog covers all of what the
        // camera sees of them.
        private void ReleaseCovered()
        {
            if (outOfInterest.IsEmpty) return;
            using NativeArray<Entity> entities = outOfInterest.ToEntityArray(Allocator.Temp);
            using NativeArray<C3ReplicaOutOfInterest> kept =
                outOfInterest.ToComponentDataArray<C3ReplicaOutOfInterest>(Allocator.Temp);
            using var covered = new NativeList<Entity>(entities.Length, Allocator.Temp);
            // Without a camera nothing is drawn: the ground under it stands in.
            Camera? camera = Camera.main;
            var view = camera != null
                ? new FogView(camera.transform.position, camera.transform.forward, camera.orthographic,
                    camera.nearClipPlane, camera.farClipPlane)
                : new FogView(new float3(0f, 1e6f, 0f), new float3(0f, -1f, 0f), true, 0f, float.PositiveInfinity);
            float time = FadeTime;
            for (int index = 0; index < entities.Length; index++)
            {
                C3ReplicaOutOfInterest building = kept[index];
                if (ShadedGround(building.Low, building.High, view, out float2 low, out float2 high) &&
                    Covers(cells, grid.Columns, grid.Rows, grid.Origin, grid.CellSize, low, high, time, switchTime,
                        ref building.Open))
                    covered.Add(entities[index]);
                else
                    EntityManager.SetComponentData(entities[index], building);
            }
            if (covered.Length > 0) EntityManager.DestroyEntity(covered.AsArray());
        }

        // The camera as the overlay sees it: a pixel's ray runs from the near
        // plane to the far one.
        public readonly struct FogView
        {
            public readonly float3 Eye;
            public readonly float3 Forward;
            public readonly bool Orthographic;
            public readonly float Near;
            public readonly float Far;

            public FogView(float3 eye, float3 forward, bool orthographic, float near, float far)
            {
                Eye = eye;
                Forward = math.normalize(forward);
                Orthographic = orthographic;
                Near = near;
                Far = far;
            }
        }

        // The ground the overlay shades a drawn box by: it is a flat mesh at
        // height 0 drawn over everything, so each point takes the fog where
        // its view ray meets height 0 between the near and far planes
        // (C3Tone.shader). False when a corner's ray meets it nowhere there:
        // the overlay leaves that corner unfogged, so nothing covers the box.
        public static bool ShadedGround(float3 low, float3 high, in FogView view, out float2 groundLow,
            out float2 groundHigh)
        {
            groundLow = new float2(float.PositiveInfinity);
            groundHigh = new float2(float.NegativeInfinity);
            for (int corner = 0; corner < 8; corner++)
            {
                float3 point = new((corner & 1) != 0 ? high.x : low.x, (corner & 2) != 0 ? high.y : low.y,
                    (corner & 4) != 0 ? high.z : low.z);
                float3 ground;
                float depth;
                if (view.Orthographic)
                {
                    if (math.abs(view.Forward.y) < 1e-6f) return false;
                    float along = -point.y / view.Forward.y;
                    ground = point + view.Forward * along;
                    depth = math.dot(point - view.Eye, view.Forward) + along;
                }
                else
                {
                    if (math.abs(view.Eye.y - point.y) < 1e-6f) return false;
                    float along = view.Eye.y / (view.Eye.y - point.y);
                    ground = view.Eye + (point - view.Eye) * along;
                    depth = math.dot(ground - view.Eye, view.Forward);
                }
                if (depth < view.Near || depth > view.Far) return false;
                groundLow = math.min(groundLow, ground.xz);
                groundHigh = math.max(groundHigh, ground.xz);
            }
            return true;
        }

        // The clouds' blur reach (C3Tone.shader FogCloudBlurRadius).
        public const float CloudBlurRadius = 6f;
        // The cells a point's fog reads: the overlay blends its cell with the
        // eight around it (OverlayAlpha), and the clouds' outer bilinear taps
        // read up to this many cells away.
        public const int CoverReach = (int)(CloudBlurRadius + 0.5f) + 1;

        // Whether the fog is opaque over the whole ground area at a time,
        // counting every cell a point there reads. The scan starts at open,
        // the cell last found open, and stops at the first open one, which it
        // leaves in open; a closing area costs a cell a check.
        public static bool Covers(NativeArray<float2> cells, int columns, int rows, float2 origin, int cellSize,
            float2 low, float2 high, float time, float switchTime, ref int open)
        {
            int2 last = new(columns - 1, rows - 1);
            int2 from = math.clamp((int2)math.floor((low - origin) / cellSize) - CoverReach, 0, last);
            int2 to = math.clamp((int2)math.floor((high - origin) / cellSize) + CoverReach, 0, last);
            int width = to.x - from.x + 1;
            int count = width * (to.y - from.y + 1);
            int start = 0;
            if (open >= 0)
            {
                int2 previous = new(open % columns, open / columns);
                if (math.all(previous >= from & previous <= to))
                    start = (previous.y - from.y) * width + previous.x - from.x;
            }
            for (int step = 0; step < count; step++)
            {
                int local = (start + step) % count;
                int cell = (from.y + local / width) * columns + from.x + local % width;
                if (CellAlpha(cells[cell], time, switchTime) >= 1f) continue;
                open = cell;
                return false;
            }
            open = -1;
            return true;
        }

        // The same for a ground area of the current view.
        public bool Covers(float2 low, float2 high, float time)
        {
            if (!active || !grid.IsCreated || !cells.IsCreated) return false;
            int open = -1;
            return Covers(cells, grid.Columns, grid.Rows, grid.Origin, grid.CellSize, low, high, FadeAt(time), switchTime, ref open);
        }

        // An observer received the full feed, but chose a country's fog.
        // A player's server-granted reveal still applies to its own view,
        // unless the player chose to see its fog.
        private bool WatchingPlayer() => SystemAPI.TryGetSingleton(out C3LocalPlayer local) &&
            (local.IsSpectator || local.ShowsFog) && !local.Sight.IsEmpty;

        private bool WatchedRevealed()
        {
            // As the server reveals everyone once the match is decided; a
            // player's own fog toggle still applies.
            if (SystemAPI.HasSingleton<C3ClientMatchDecided>() &&
                SystemAPI.GetSingleton<C3LocalPlayer>().IsSpectator) return true;
            // Where cheats edit the fog, a spectator reads the server's reveal
            // with each edit (C3WorldEditingServer); a player who chose its fog
            // (the Editor's Ctrl+F) keeps it under a revealing rule. Otherwise
            // it follows the balloon research.
            if (SystemAPI.TryGetSingleton(out C3ClientEditedFog edited) && SystemAPI.TryGetSingleton(out C3LocalPlayer watcher) &&
                watcher.IsSpectator)
                return (edited.Revealed & watcher.Sight.Mask) != 0;
            C3ReplicaBootstrap? bootstrap = World.GetExistingSystemManaged<C3ClientContentStreamingSystem>()?.Bootstrap;
            if (bootstrap == null || !SystemAPI.TryGetSingleton(out C3LocalPlayer local)) return false;
            var teams = C3VisionTeam.Assign(bootstrap.Blueprint.Participants);
            C3ResearchCatalog research = C3WorldCatalogAccess.Get(EntityManager).Research;
            foreach (C3VisionTeam team in teams)
            {
                if (C3ClientReplicationReceiveSystem.EconomyOf(EntityManager, team.PlayerSlot) is not { } economy) continue;
                foreach (C3Research definition in research.Definitions)
                    if (definition.Effect is C3ResearchEffect.Balloon &&
                        economy.Player.ResearchState(definition).Availability == C3ResearchAvailability.Completed)
                        foreach (C3VisionTeam member in teams)
                            if (member.Team == team.Team && local.Sight.Contains(member.PlayerSlot)) return true;
            }
            return false;
        }

        private bool Initialize()
        {
            C3ReplicaBootstrap? bootstrap = World.GetExistingSystemManaged<C3ClientContentStreamingSystem>()?.Bootstrap;
            // The server tells a revealed client so before its snapshot; once
            // the snapshot is in, the reveal is known.
            if (bootstrap == null || !SystemAPI.TryGetSingleton(out C3LocalPlayer local) ||
                !SystemAPI.TryGetSingleton(out C3NationUnitCatalogReference catalog) ||
                !SystemAPI.TryGetSingleton(out C3ClientReplicationState replication) ||
                replication.Phase != C3ClientReplicationPhase.Active)
            {
                return false;
            }

            WorldTerrainBlueprint terrain = bootstrap.Blueprint.Terrain;
            ref BlobArray<C3GameplayDefinitionBlob> definitions = ref catalog.Blob.Value.GameplayDefinitions;
            // The grid reaches past the map by the farthest sight, so a disk at
            // its edge stays round over the edge world (C3EdgeWorld).
            int margin = 0;
            for (int index = 0; index < definitions.Length; index++)
                margin = math.max(margin, (int)definitions[index].VisionRadius);
            grid = new C3VisionGrid(terrain.Width + 2 * margin, terrain.Height + 2 * margin, FogCellSize, 1,
                Allocator.Persistent);
            // A spectator sees everything, as the original turns fog off for
            // spectators.
            sight = local.Sight;
            showsFog = local.ShowsFog;
            hidesFog = local.HidesFog;
            watchedRevealed = WatchingPlayer() && WatchedRevealed();
            editing = EditorMode;
            active = !editing && !hidesFog && !sight.IsEmpty &&
                (WatchingPlayer() ? !watchedRevealed : !SystemAPI.HasSingleton<C3ClientFogRevealed>());
            Shader.SetGlobalFloat(EnabledId, active ? 1f : 0f);
            Shader.SetGlobalVector(GridId, new Vector4(grid.Origin.x, grid.Origin.y, grid.Columns, grid.Rows));
            Shader.SetGlobalFloat(MarginId, margin);
            Shader.SetGlobalFloat(EdgeId, 1f);
            if (!active)
            {
                ReleaseCells();
                switching = false;
                return true;
            }

            var teams = C3VisionTeam.Assign(bootstrap.Blueprint.Participants);
            ulong viewer = 0;
            uint maximumSlot = 0;
            foreach (C3VisionTeam team in teams)
            {
                maximumSlot = math.max(maximumSlot, team.PlayerSlot);
                if (sight.Contains(team.PlayerSlot)) viewer |= 1UL << team.Team;
            }
            ownBySlot = new NativeArray<byte>((int)maximumSlot + 1, Allocator.Persistent);
            foreach (C3VisionTeam team in teams)
                ownBySlot[(int)team.PlayerSlot] = (viewer & 1UL << team.Team) != 0 ? (byte)1 : (byte)0;

            diskByDefinition = new NativeArray<int>(catalog.Blob.Value.NationUnits.Length, Allocator.Persistent);
            using var diskByRadius = new NativeHashMap<int, int>(16, Allocator.Temp);
            for (int index = 0; index < diskByDefinition.Length; index++)
            {
                int radius = (int)catalog.Blob.Value.DefinitionAt(index).VisionRadius;
                if (radius <= 0)
                {
                    diskByDefinition[index] = -1;
                    continue;
                }
                if (!diskByRadius.TryGetValue(radius, out int disk))
                {
                    disk = grid.AddDisk(radius);
                    diskByRadius.Add(radius, disk);
                }
                diskByDefinition[index] = disk;
            }

            changedRows = new NativeArray<int2>(grid.Rows, Allocator.Persistent);
            for (int row = 0; row < changedRows.Length; row++) changedRows[row] = new int2(int.MaxValue, int.MinValue);
            if (missionReveals.Count > 0)
            {
                for (int i = 0; i < missionReveals.Count; i++)
                {
                    int cell = grid.CellOf(missionReveals[i].Center);
                    if (cell < 0) continue;
                    int disk = grid.AddDisk(missionReveals[i].Radius);
                    grid.Stamp(0, cell, disk, 1);
                }
                switching = true;
            }
            if (cells.IsCreated && cells.Length == grid.CellCount) return true;

            // Everything starts in fog, fully faded in; a switch from a view
            // without fog starts clear, so the new fog fades in.
            ReleaseCells();
            Shader.SetGlobalFloat(EnabledId, 1f);
            cells = new NativeArray<float2>(grid.CellCount, Allocator.Persistent);
            for (int cell = 0; cell < cells.Length; cell++) cells[cell] = new float2(-1e6f, switching ? 0f : 3f);
            buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, grid.CellCount, UnsafeUtility.SizeOf<float2>())
            {
                name = "C3 Fog Cells"
            };
            buffer.SetData(cells);
            Shader.SetGlobalBuffer(CellsId, buffer);
            Shader.SetGlobalFloat(SwitchId, switchTime);
            return true;
        }

        private void Upload()
        {
            foreach (int row in changedRowList)
            {
                int2 span = changedRows[row];
                changedRows[row] = new int2(int.MaxValue, int.MinValue);
                int first = row * grid.Columns + span.x;
                buffer!.SetData(cells, first, first, span.y - span.x + 1);
            }
            changedRowList.Clear();
        }

        private struct Source
        {
            public int Cell;
            public int Disk;
        }

        private struct Placement
        {
            public Entity Entity;
            public Source Next;
        }

        [BurstCompile]
        private struct DetectSources : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public ComponentTypeHandle<LocalTransform> Transforms;
            [ReadOnly] public ComponentTypeHandle<WorldEntityOwner> Owners;
            [ReadOnly] public ComponentTypeHandle<C3NationUnitIndex> Definitions;
            [ReadOnly] public ComponentTypeHandle<C3LifeState> Lives;
            [ReadOnly] public ComponentTypeHandle<C3ConstructionSite> Sites;
            [ReadOnly] public ComponentTypeHandle<C3UnitActivity> Activities;
            [ReadOnly] public C3VisionGrid Grid;
            [ReadOnly] public NativeArray<byte> OwnBySlot;
            [ReadOnly] public NativeArray<int> DiskByDefinition;
            [ReadOnly] public NativeParallelHashMap<Entity, Source> Sources;
            public uint Version;
            public NativeList<Placement> Placements;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                if (!chunk.DidOrderChange(Version) &&
                    !chunk.DidChange(ref Transforms, Version) &&
                    !chunk.DidChange(ref Owners, Version) &&
                    !chunk.DidChange(ref Lives, Version) &&
                    !chunk.DidChange(ref Sites, Version) &&
                    !chunk.DidChange(ref Activities, Version))
                    return;

                var entities = chunk.GetNativeArray(Entities);
                var transforms = chunk.GetNativeArray(ref Transforms);
                var owners = chunk.GetNativeArray(ref Owners);
                var definitions = chunk.GetNativeArray(ref Definitions);
                bool hasLives = chunk.Has(ref Lives);
                var lives = hasLives ? chunk.GetNativeArray(ref Lives) : default;
                bool hasSites = chunk.Has(ref Sites);
                var sites = hasSites ? chunk.GetNativeArray(ref Sites) : default;
                bool hasActivities = chunk.Has(ref Activities);
                var activities = hasActivities ? chunk.GetNativeArray(ref Activities) : default;
                for (int index = 0; index < chunk.Count; index++)
                {
                    uint owner = owners[index].SlotId.Value;
                    int definition = definitions[index].BlobArrayIndex;
                    bool sees = owner < OwnBySlot.Length && OwnBySlot[(int)owner] != 0 &&
                        (!hasLives || lives[index].IsAlive) &&
                        (!hasSites || sites[index].Status == C3ConstructionStatus.Complete) &&
                        (!hasActivities || activities[index].Kind != C3UnitActivityKind.Interior) &&
                        definition < DiskByDefinition.Length && DiskByDefinition[definition] >= 0;
                    Source next = sees
                        ? new Source { Cell = Grid.CellOf(transforms[index].Position.xz), Disk = DiskByDefinition[definition] }
                        : new Source { Cell = -1, Disk = -1 };
                    bool known = Sources.TryGetValue(entities[index], out Source previous);
                    if (known ? previous.Cell == next.Cell && previous.Disk == next.Disk : !sees) continue;
                    Placements.Add(new Placement { Entity = entities[index], Next = next });
                }
            }
        }

        [BurstCompile]
        private struct ApplySources : IJob
        {
            public C3VisionGrid Grid;
            public NativeParallelHashMap<Entity, Source> Sources;
            [ReadOnly] public NativeList<Placement> Placements;
            public EntityQueryMask Mask;
            public bool FindVanished;
            public NativeList<Entity> Vanished;
            public NativeList<C3VisionFlip> Flips;
            public NativeArray<float2> Cells;
            public NativeArray<int2> ChangedRows;
            public NativeList<int> ChangedRowList;
            public float Time;
            public float SwitchTime;

            public void Execute()
            {
                // Replicas that left interest, died out or were deleted take
                // their sight with them.
                Vanished.Clear();
                if (FindVanished)
                {
                    foreach (var source in Sources)
                        if (!Mask.MatchesIgnoreFilter(source.Key)) Vanished.Add(source.Key);
                }
                foreach (Entity entity in Vanished)
                {
                    Source source = Sources[entity];
                    Grid.Stamp(0, source.Cell, source.Disk, -1);
                    Sources.Remove(entity);
                }

                foreach (Placement placement in Placements)
                {
                    bool known = Sources.TryGetValue(placement.Entity, out Source previous);
                    if (placement.Next.Disk >= 0)
                    {
                        if (known) Grid.Move(0, previous.Cell, previous.Disk, 0, placement.Next.Cell, placement.Next.Disk);
                        else Grid.Stamp(0, placement.Next.Cell, placement.Next.Disk, 1);
                        Sources[placement.Entity] = placement.Next;
                    }
                    else
                    {
                        if (known) Grid.Stamp(0, previous.Cell, previous.Disk, -1);
                        Sources.Remove(placement.Entity);
                    }
                }

                // A flipped cell fades to its new target from where it is.
                Grid.Publish(Flips);
                foreach (C3VisionFlip flip in Flips)
                {
                    float from = CellAlpha(Cells[flip.Cell], Time, SwitchTime);
                    Cells[flip.Cell] = new float2(Time, from + (flip.Visible ? 0f : 2f));
                    int row = flip.Cell / Grid.Columns;
                    int column = flip.Cell - row * Grid.Columns;
                    int2 span = ChangedRows[row];
                    if (span.x == int.MaxValue) ChangedRowList.Add(row);
                    ChangedRows[row] = new int2(math.min(span.x, column), math.max(span.y, column));
                }
            }
        }
    }

    // After a switch, every cell not already settled on the new view fades
    // to it from where it is, all at once.
    [BurstCompile]
    internal struct Retarget : IJob
    {
        [ReadOnly] public NativeArray<byte> Visible;
        public NativeArray<float2> Cells;
        public float Time;
        public float SwitchTime;

        public void Execute()
        {
            for (int cell = 0; cell < Cells.Length; cell++)
            {
                float target = Visible[cell] != 0 ? 0f : 1f;
                float alpha = C3ClientFogSystem.CellAlpha(Cells[cell], Time, SwitchTime);
                if (alpha == target && (Cells[cell].y >= 1.5f ? 1f : 0f) == target) continue;
                Cells[cell] = new float2(Time, alpha + 2f * target);
            }
        }
    }

    // A read-only fog test for jobs; everything is visible without pixels,
    // so a default view (no fog) is valid in a job.
    public struct C3ClientFogView
    {
        [ReadOnly, NativeDisableContainerSafetyRestriction] public NativeArray<byte> Pixels;
        public float2 Origin;
        public int CellSize;
        public int Columns;
        public int Rows;

        public readonly bool IsVisible(float2 position)
        {
            if (!Pixels.IsCreated) return true;
            int2 cell = math.clamp((int2)math.floor((position - Origin) / CellSize), 0,
                new int2(Columns - 1, Rows - 1));
            return Pixels[cell.y * Columns + cell.x] != 0;
        }

        // Whether the player sees every cell of a ground area.
        public readonly bool SeesAll(float2 low, float2 high)
        {
            if (!Pixels.IsCreated) return true;
            int2 last = new(Columns - 1, Rows - 1);
            int2 from = math.clamp((int2)math.floor((low - Origin) / CellSize), 0, last);
            int2 to = math.clamp((int2)math.floor((high - Origin) / CellSize), 0, last);
            for (int z = from.y; z <= to.y; z++)
                for (int x = from.x; x <= to.x; x++)
                    if (Pixels[z * Columns + x] == 0) return false;
            return true;
        }

        // Whether the overlay lets anything of a ground area through: a
        // fogged cell blends toward each seen neighbour (OverlayAlpha), so it
        // shows partly everywhere but its centre once a cell around it is seen.
        public readonly bool ShowsAny(float2 low, float2 high)
        {
            if (!Pixels.IsCreated) return true;
            int2 last = new(Columns - 1, Rows - 1);
            int2 from = math.clamp((int2)math.floor((low - Origin) / CellSize) - 1, 0, last);
            int2 to = math.clamp((int2)math.floor((high - Origin) / CellSize) + 1, 0, last);
            for (int z = from.y; z <= to.y; z++)
                for (int x = from.x; x <= to.x; x++)
                    if (Pixels[z * Columns + x] != 0) return true;
            return false;
        }
    }
}
