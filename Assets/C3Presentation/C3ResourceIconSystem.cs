// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using C3Gameplay;
using C3Objects;
using C3Runtime;
using C3UI.Assets;
using C3UI.Screens.UnitControl;
using C3World;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using C3Replication;

namespace C3Presentation
{
    // The round icons over gold, iron and coal deposits (the original's envhud).
    //
    // In the original every env deposit of resource type gold or above gets
    // a centred 'hud.res.<type>' image (a 60x60 cell of the hud 'icons'
    // texture). Stone, wood and food get none. The original anchors it at
    // the object's position plus TerrainOffset (2) on world Y, projects that
    // to whole pixels and hides it when the anchor leaves the view, is nearer than
    // MinDistance (1) or farther than map width + height; it fades in from
    // MinDistance to MidDistance (10). Scale stays 1 without free zoom. The
    // GUI draws after the world and the fog overlay, without a depth test.
    //
    // It shows while the deposit's cell is in the player's sight
    // (GetFOWLOSData > 0), fading in over 0.75 s and out over 0.5 s; the
    // icon stays over an occupied or captured mine and goes with the deposit.
    // After the player's geology research it also shows in fog, at half
    // opacity.
    //
    // Ours adds a built mine's count over its icon for whoever may inspect
    // the mine (its owner, allies, spectators): peasants inside, those
    // reserved on their way in, and its seats. The Mine counts setting
    // turns it off.
    [DisableAutoCreation]
    [UpdateInGroup(typeof(PresentationSystemGroup))]
    [UpdateAfter(typeof(C3ClientFogSystem))]
    [UpdateAfter(typeof(C3BuildingHealthBarSystem))]
    [UpdateBefore(typeof(Unity.Rendering.EntitiesGraphicsSystem))]
    public partial class C3ResourceIconSystem : SystemBase
    {
        private const float TerrainOffset = 2f;
        private const float MinDistance = 1f;
        private const float MidDistance = 10f;
        // The original's local fade calls; no serialized timing fields.
        private const float FadeInSeconds = 3f / 4;
        private const float FadeOutSeconds = 1f / 2;
        // A building's HUD column (its HP bar, a mine's count, its status
        // badge) stands where the original draws the bar, a mine's over its
        // deposit's icon, a transport's up its mast. One size at every
        // distance. Columns and icons go off the view as their objects do:
        // culled only once their anchor is this many pixels out.
        private const float OffscreenMargin = 200f;
        // The original bar's height in screen pixels.
        private const float BarPixels = 8f;
        // How far up from a transport's hull top towards its mast top its
        // column stands: over the sails, at about the crow's nest.
        private const float MastFraction = .45f;
        // A column's count and badge are their full size at the match's
        // default view and scale with the square root of how much nearer or
        // farther the camera is, within these bounds: they stay readable far
        // out without growing past the buildings near in.
        private const float ReferenceDistance = 110f;
        private const float SmallestColumn = .6f;
        private const float LargestColumn = 1.25f;

        internal readonly C3ResourceIconState state = new();
        private UnitControlView? unitControl;
        private C3Runtime.C3Settings? settings;
        private C3UI.C3HotkeyInput? hotkeys;
        private C3ClientReplicationReceiveSystem? receive;
        private NativeList<C3BuildingHud> huds;
        private NativeList<C3BuildingHud> shownHuds;
        // Each building's column in huds, by its id.
        private readonly Dictionary<ulong, int> columns = new();
        // This frame's groups, from their modes and the badge key, and the
        // object under the cursor a hover group shows.
        private BadgeShow showMines, showTransports, showProduction, showUpgrades;
        private C3ClientPlayerView? playerView;
        private ulong hoveredId;
        private EntityQuery deposits;
        private EntityQuery mines;
        private EntityQuery localPlayers;
        private EntityQuery producers;
        private EntityQuery passengerUnits;
        private EntityQuery boardingUnits;
        private C3UiAssetCatalog? catalog;
        private NativeList<C3StatusBadge> badges;
        private NativeList<C3StatusBadge> shownBadges;
        private NativeList<C3PassengerCount> passengers;
        private NativeList<C3PassengerCount> shownPassengers;
        private readonly Dictionary<string, int> badgeIcons = new();
        private readonly Dictionary<uint, int> researchIcons = new();
        private readonly Dictionary<C3NationUnitId, int> productIcons = new();
        private readonly Dictionary<uint, int> unitIcons = new();
        private readonly Dictionary<C3ResourceKind, int> resourceIcons = new();
        private readonly List<C3ResourceCost> price = new();
        private readonly C3PassengerOrder passengerOrder = new();
        private readonly List<(C3NationUnitId Id, int Icon, short Count, short Coming)> passengerTypes = new();
        private Comparison<(C3NationUnitId Id, int Icon, short Count, short Coming)>? passengerComparison;
        // The counts of the built mines the viewer may inspect, by mine id.
        private NativeParallelHashMap<ulong, C3MineAvailability> mineCounts;
        private NativeParallelHashMap<Entity, float> alphas;
        private NativeList<C3ResourceIcon> icons;
        // What the HUD draws; replaced only when the frame's icons differ.
        private NativeList<C3ResourceIcon> shown;
        private NativeArray<Rect> uvs;
        // This frame's buildings that may show a research or production badge,
        // and the research hosts at work in the economies the viewer inspects.
        private NativeList<BadgeCandidate> badgeCandidates;
        private NativeParallelHashSet<ulong> workingHosts;
        private float maxDistance;
        private int depositOrder = -1;

        protected override void OnCreate()
        {
            deposits = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3ResourceDeposit, LocalTransform, C3EntitiesGraphicsBinding>()
                .Build(this);
            mines = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3MineAvailability, C3ConstructionSite, WorldEntityIdentity, WorldEntityOwner, C3LifeState>()
                .Build(this);
            localPlayers = new EntityQueryBuilder(Allocator.Temp).WithAll<C3LocalPlayer>().Build(this);
            producers = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3ConstructionSite, WorldEntityIdentity, WorldEntityOwner, LocalTransform>()
                .Build(this);
            passengerUnits = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3Interior, C3NationUnitIndex>()
                .Build(this);
            boardingUnits = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3TransportBoarding, C3NationUnitIndex>()
                .Build(this);
            huds = new NativeList<C3BuildingHud>(Allocator.Persistent);
            shownHuds = new NativeList<C3BuildingHud>(Allocator.Persistent);
            badges = new NativeList<C3StatusBadge>(Allocator.Persistent);
            shownBadges = new NativeList<C3StatusBadge>(Allocator.Persistent);
            passengers = new NativeList<C3PassengerCount>(Allocator.Persistent);
            shownPassengers = new NativeList<C3PassengerCount>(Allocator.Persistent);
            alphas = new NativeParallelHashMap<Entity, float>(64, Allocator.Persistent);
            mineCounts = new NativeParallelHashMap<ulong, C3MineAvailability>(16, Allocator.Persistent);
            icons = new NativeList<C3ResourceIcon>(Allocator.Persistent);
            shown = new NativeList<C3ResourceIcon>(Allocator.Persistent);
            badgeCandidates = new NativeList<BadgeCandidate>(Allocator.Persistent);
            workingHosts = new NativeParallelHashSet<ulong>(64, Allocator.Persistent);
        }

        protected override void OnDestroy()
        {
            if (unitControl != null) unitControl.ClearResourceIcons(state);
            state.Icons = default;
            state.Huds = default;
            state.Badges = default;
            state.Passengers = default;
            state.NotifyChanged();
            huds.Dispose();
            shownHuds.Dispose();
            badges.Dispose();
            shownBadges.Dispose();
            passengers.Dispose();
            shownPassengers.Dispose();
            C3GeneratedObject.Destroy(state.Atlas);
            state.Atlas = null;
            alphas.Dispose();
            mineCounts.Dispose();
            icons.Dispose();
            shown.Dispose();
            badgeCandidates.Dispose();
            workingHosts.Dispose();
            if (uvs.IsCreated) uvs.Dispose();
        }

        // looks: the match's own interface data, never the menu's, whose
        // addons may differ from the match's.
        internal void Configure(C3Runtime.C3Process process, string gameRoot, float mapWidth, float mapHeight, UnitControlView view,
            C3InterfaceLooks looks, C3ClientPlayerView? playerView = null, C3Runtime.C3AddonSet? addons = null)
        {
            maxDistance = mapWidth + mapHeight;
            catalog = C3UiAssetCatalog.Load(process, gameRoot, addons);
            uvs = new NativeArray<Rect>(3, Allocator.Persistent);
            string? atlasPath = null;
            var missing = new List<string>();
            for (int kind = 0; kind < uvs.Length; kind++)
            {
                // A C3ResourceDepositKind's resource shows the HUD's marker
                // the interface data gives it. The icons are cosmetic: one
                // whose marker the HUD lacks, or keeps on another texture
                // than the first's, draws nothing and the match goes on.
                C3ResourceKind resource = (C3ResourceDepositKind)(kind + 1) switch
                {
                    C3ResourceDepositKind.Gold => C3ResourceKind.Gold,
                    C3ResourceDepositKind.Iron => C3ResourceKind.Iron,
                    _ => C3ResourceKind.Coal
                };
                string marker = looks.Resources.FirstOrDefault(view => view.Resource == resource)?.Marker ?? string.Empty;
                if (!catalog.TryResolve(marker, out string? path, out C3UiImageCoordinates coordinates) ||
                    (atlasPath != null && !string.Equals(atlasPath, path, StringComparison.OrdinalIgnoreCase)))
                {
                    missing.Add($"{resource} ('{marker}')");
                    continue;
                }
                if (state.Atlas == null)
                {
                    try
                    {
                        state.Atlas = C3GeneratedObject.Mark(C3UiBitmapReader.Read(catalog.ResolveTexturePath(path)));
                    }
                    catch (Exception exception) when (exception is IOException or InvalidDataException)
                    {
                        missing.Add($"{resource} ('{marker}': {exception.Message})");
                        continue;
                    }
                    atlasPath = path;
                    state.Atlas.filterMode = FilterMode.Bilinear;
                    state.Atlas.wrapMode = TextureWrapMode.Clamp;
                }

                RectInt rect = coordinates.Resolve(state.Atlas.width, state.Atlas.height);
                uvs[kind] = new Rect(
                    (float)rect.xMin / state.Atlas.width,
                    (float)(state.Atlas.height - rect.yMax) / state.Atlas.height,
                    (float)rect.width / state.Atlas.width,
                    (float)rect.height / state.Atlas.height);
            }
            if (missing.Count > 0)
                Debug.LogWarning("The HUD has no deposit icon for " + string.Join(", ", missing) + "; those deposits show none.");

            unitControl = view;
            this.playerView = playerView;
            settings = process.Settings;
            hotkeys = process.Hotkeys;
            view.ConfigureResourceIcons(state);
        }

        // Whether deposits of this kind draw an icon: its marker resolved.
        internal bool Draws(C3ResourceDepositKind kind) => uvs.IsCreated && uvs[(int)kind - 1].width > 0f;

        protected override void OnUpdate()
        {
            if (unitControl == null) return;
            int order = deposits.GetCombinedComponentOrderVersion();
            if (order != depositOrder)
            {
                depositOrder = order;
                ForgetVanished();
            }

            icons.Clear();
            Camera camera = Camera.main;
            if (camera != null && camera.pixelHeight > 0)
            {
                // Until the fog knows the player's view, every deposit counts
                // as fogged, so none flashes in and out while the snapshot
                // arrives.
                C3ClientFogSystem? fog = World.GetExistingSystemManaged<C3ClientFogSystem>();
                mineCounts.Clear();
                ReadBadgeModes();
                if (!mines.IsEmpty && showMines != BadgeShow.None)
                    new CollectMineCountsJob
                    {
                        Inspectable = InspectableSlots(), Counts = mineCounts, All = showMines == BadgeShow.All,
                        HoveredId = hoveredId, Selected = GetComponentLookup<C3Selected>(true)
                    }.Run(mines);
                new CollectIconsJob
                {
                    Unknown = fog == null || !fog.Ready,
                    Geology = C3ClientReplicationReceiveSystem.LocalEconomyOf(EntityManager)?.Player.Geology == true,
                    Fog = fog != null ? fog.View : default,
                    ViewProjection = camera.projectionMatrix * camera.worldToCameraMatrix,
                    Camera = camera.transform.position,
                    MaxDistance = maxDistance,
                    // GUI fades run on real time, not the match clock.
                    FadeIn = UnityEngine.Time.deltaTime / FadeInSeconds,
                    FadeOut = UnityEngine.Time.deltaTime / FadeOutSeconds,
                    Margin = new float2(2f * OffscreenMargin / camera.pixelWidth, 2f * OffscreenMargin / camera.pixelHeight),
                    Uvs = uvs,
                    Alphas = alphas,
                    Icons = icons
                }.Run(deposits);
            }

            huds.Clear();
            columns.Clear();
            badges.Clear();
            passengers.Clear();
            if (camera != null && camera.pixelHeight > 0)
                CollectColumns(camera);

            // A still camera with settled fades draws the same mesh: keep it.
            bool sameIcons = icons.Length == shown.Length && icons.AsArray().ArraysEqual(shown.AsArray());
            bool sameBadges = huds.Length == shownHuds.Length && huds.AsArray().ArraysEqual(shownHuds.AsArray()) &&
                badges.Length == shownBadges.Length && badges.AsArray().ArraysEqual(shownBadges.AsArray()) &&
                passengers.Length == shownPassengers.Length && passengers.AsArray().ArraysEqual(shownPassengers.AsArray());
            if (sameIcons && sameBadges) return;
            shown.CopyFrom(icons);
            state.Icons = shown.AsArray().AsReadOnly();
            shownHuds.CopyFrom(huds);
            state.Huds = shownHuds.AsArray().AsReadOnly();
            shownBadges.CopyFrom(badges);
            shownPassengers.CopyFrom(passengers);
            state.Badges = shownBadges.AsArray().AsReadOnly();
            state.Passengers = shownPassengers.AsArray().AsReadOnly();
            state.NotifyChanged();
        }

        // One column per building with anything to show: its HP bar (any
        // owner, by the original's rules, C3BuildingHealthBarSystem), a
        // mine's count, and for the buildings the viewer may inspect their
        // running research, else their production; one over each loaded
        // transport, its passengers. Only where the viewer sees it now.
        private void CollectColumns(Camera camera)
        {
            C3ClientFogSystem? fog = World.GetExistingSystemManaged<C3ClientFogSystem>();
            if (catalog == null || fog == null || !fog.Ready) return;
            receive ??= World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>();
            if (World.GetExistingSystemManaged<C3BuildingHealthBarSystem>() is { } healthBars)
                foreach (C3HealthBar bar in healthBars.Bars)
                    if (Column(bar.Entity, bar.Id, camera, fog.View, out int column))
                        huds[column] = huds[column].WithHealth(bar.HealthRatio);
            foreach (var mine in mineCounts)
                if (receive != null && receive.TryGetReplicaEntity(mine.Key, out Entity entity) &&
                    Column(entity, mine.Key, camera, fog.View, out int column))
                    huds[column] = huds[column].WithCount(mine.Value.OccupantCount, mine.Value.ReservedCount,
                        mine.Value.Capacity);

            uint inspectable = InspectableSlots();
            if (inspectable == 0) return;
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
            double tick = SystemAPI.TryGetSingleton(out C3ReplicaClock clock) ? clock.EstimatedServerTick : 0;
            workingHosts.Clear();
            if (showUpgrades != BadgeShow.None)
                for (uint owner = 1; owner <= C3ControlSet.MaximumSlot; owner++)
                    if (Inspects(inspectable, owner) && C3ClientReplicationReceiveSystem.EconomyOf(EntityManager, owner) is { } hosts)
                        foreach (KeyValuePair<ulong, C3ResearchHostState> host in hosts.Hosts)
                            if (host.Value.IsWorking) workingHosts.Add(host.Key);
            badgeCandidates.Clear();
            if (showUpgrades != BadgeShow.None || showProduction != BadgeShow.None)
                new CollectBadgeCandidatesJob
                {
                    Inspectable = inspectable, Upgrades = showUpgrades, Production = showProduction,
                    HoveredId = hoveredId, WorkingHosts = workingHosts,
                    Selected = GetComponentLookup<C3Selected>(true),
                    Queues = GetComponentLookup<C3ProductionReplicaState>(true),
                    Entries = GetBufferLookup<C3ProductionReplicaEntry>(true), Candidates = badgeCandidates
                }.Run(producers);
            foreach (BadgeCandidate candidate in badgeCandidates)
            {
                (Entity entity, ulong id, uint slot) = (candidate.Entity, candidate.Id, candidate.Slot);
                C3LocalEconomyState? economy = C3ClientReplicationReceiveSystem.EconomyOf(EntityManager, slot);
                C3ResearchHostState host = default;
                bool researching = Shows(showUpgrades, entity, id) && economy != null &&
                    economy.Hosts.TryGetValue(id, out host) && host.IsWorking;
                bool producing = !researching && Shows(showProduction, entity, id) && Producing(entity);
                if (!researching && !producing || !Column(entity, id, camera, fog.View, out int column)) continue;
                float2 center = huds[column].Base;
                if (researching)
                {
                    AddResearch(catalogs, tick, center, id, host);
                    continue;
                }
                AddProduction(entity, id, center, catalogs, economy);
            }
            // A ship hosts its own individual upgrades (ferry.1); a loaded
            // one shows its passengers instead.
            if (showUpgrades != BadgeShow.None && receive != null)
                for (uint owner = 1; owner <= C3ControlSet.MaximumSlot; owner++)
                    if (Inspects(inspectable, owner) && C3ClientReplicationReceiveSystem.EconomyOf(EntityManager, owner) is { } hosts)
                        foreach (KeyValuePair<ulong, C3ResearchHostState> host in hosts.Hosts)
                            if (host.Value.IsWorking && receive.TryGetReplicaEntity(host.Key, out Entity unit) &&
                                EntityManager.HasComponent<C3Unit>(unit) && Shows(showUpgrades, unit, host.Key) &&
                                Column(unit, host.Key, camera, fog.View, out int column))
                                AddResearch(catalogs, tick, huds[column].Base, host.Key, host.Value);

            if (showTransports != BadgeShow.None) CollectPassengers(catalogs, inspectable, camera, fog.View);
        }

        // The building's column, added the first time it has anything.
        private bool Column(Entity entity, ulong id, Camera camera, C3ClientFogView fogView, out int column)
        {
            if (columns.TryGetValue(id, out column)) return true;
            column = -1;
            if (!ColumnBase(entity, camera, fogView, out float2 bottom, out bool overDeposit, out float2 barSize,
                    out float size))
                return false;
            column = huds.Length;
            columns[id] = column;
            huds.Add(new C3BuildingHud(bottom, id, overDeposit, barSize, size));
            return true;
        }

        // The column's bottom middle as a viewport fraction (y down), where
        // the original's bar has its bottom: above the root by the original's
        // lift (C3BuildingHealthBarSystem.Lift), scaled with the object; over
        // a mine's deposit icon (overDeposit); up a transport's mast.
        // The bar is as wide as 0.9 of its custom box on screen.
        private bool ColumnBase(Entity entity, Camera camera, C3ClientFogView fogView, out float2 bottom,
            out bool overDeposit, out float2 barSize, out float size)
        {
            size = 1f;
            bottom = default;
            overDeposit = false;
            barSize = default;
            if (!EntityManager.HasComponent<LocalTransform>(entity)) return false;
            // A dead or sinking host shows nothing over it, its passengers
            // and research included.
            if (EntityManager.HasComponent<C3LifeState>(entity) &&
                !EntityManager.GetComponentData<C3LifeState>(entity).IsAlive) return false;
            // Nor does a host out of sight: inside another, or hidden by a
            // mission.
            if (EntityManager.HasComponent<C3Interior>(entity)) return false;
            LocalTransform transform = EntityManager.GetComponentData<LocalTransform>(entity);
            if (!fogView.IsVisible(transform.Position.xz)) return false;
            LocalTransform grounded = EntityManager.HasComponent<C3EntitiesGraphicsBinding>(entity)
                ? EntityManager.GetComponentData<C3EntitiesGraphicsBinding>(entity).GroundedTransform(transform)
                : transform;
            if (math.distance(grounded.Position, (float3)camera.transform.position) > maxDistance) return false;
            bool selectable = EntityManager.HasComponent<C3Selectable>(entity);
            C3Selectable shape = selectable ? EntityManager.GetComponentData<C3Selectable>(entity) : default;
            Vector3 point;
            if (EntityManager.HasComponent<C3MineAvailability>(entity) && DepositIcon(entity, out float3 icon))
            {
                point = camera.WorldToScreenPoint(icon);
                overDeposit = true;
            }
            else if (EntityManager.HasComponent<C3ConstructionSite>(entity) && selectable)
            {
                Vector3 root = camera.WorldToScreenPoint(grounded.Position);
                float pixelsPerMetre = math.abs(camera.WorldToScreenPoint(grounded.Position +
                    (float3)camera.transform.right).x - root.x);
                float top = math.round(root.y) +
                    math.floor(C3BuildingHealthBarSystem.Lift(shape) * transform.Scale * pixelsPerMetre);
                point = new Vector3(math.round(root.x), top - BarPixels, root.z);
            }
            else
            {
                // The custom ray box is the original's hit box: a ship's hull
                // alone, where its local bounds reach the mast top.
                float hullTop = !selectable ? 0f : (shape.UsesCustomRayBounds != 0
                    ? shape.CustomRayBoundsMaximum.y
                    : shape.LocalBoundsCenter.y + shape.LocalBoundsExtents.y) * transform.Scale;
                float drawnTop = selectable ? (shape.DrawnBoundsCenter.y + shape.DrawnBoundsExtents.y) * transform.Scale : 0f;
                point = camera.WorldToScreenPoint(grounded.Position +
                    new float3(0f, math.lerp(hullTop, drawnTop, MastFraction), 0f));
            }
            // The column rises from its bottom: gone once that is above the
            // view, still partly in it a while below.
            if (point.z <= 0f || point.x < -OffscreenMargin || point.x > camera.pixelWidth + OffscreenMargin ||
                point.y < -OffscreenMargin || point.y > camera.pixelHeight + BarPixels) return false;
            float width = 3f;
            if (selectable)
            {
                C3SelectionRayBox box = C3SelectionRayBox.Create(shape, grounded);
                float left = float.MaxValue, right = float.MinValue;
                for (int corner = 0; corner < 8; corner++)
                {
                    float x = camera.WorldToScreenPoint(box.Corner(corner)).x;
                    left = math.min(left, x);
                    right = math.max(right, x);
                }
                width = math.max(3f, math.round((right - left) * .9f));
            }
            barSize = new float2(width / camera.pixelWidth, BarPixels / camera.pixelHeight);
            bottom = new float2(point.x / camera.pixelWidth, 1f - point.y / camera.pixelHeight);
            float distance = math.max(1f, math.distance(grounded.Position, (float3)camera.transform.position));
            size = math.round(100f * math.clamp(math.sqrt(ReferenceDistance / distance), SmallestColumn, LargestColumn)) / 100f;
            return true;
        }

        // Where a mine's deposit draws its icon (Anchor).
        private bool DepositIcon(Entity mine, out float3 icon)
        {
            icon = default;
            ulong deposit = EntityManager.GetComponentData<C3ConstructionSite>(mine).BoundDepositEntityId;
            if (deposit == 0 || receive == null || !receive.TryGetReplicaEntity(deposit, out Entity entity) ||
                !EntityManager.HasComponent<LocalTransform>(entity)) return false;
            LocalTransform transform = EntityManager.GetComponentData<LocalTransform>(entity);
            if (EntityManager.HasComponent<C3EntitiesGraphicsBinding>(entity))
                transform = EntityManager.GetComponentData<C3EntitiesGraphicsBinding>(entity).GroundedTransform(transform);
            icon = Anchor(transform.Position);
            return true;
        }

        private static bool Inspects(uint inspectable, uint slot) =>
            slot is >= 1 and <= C3ControlSet.MaximumSlot && (inspectable & (1u << (int)(slot - 1))) != 0;

        private static byte Percent(double fraction) => (byte)math.clamp((int)(fraction * 100), 0, 100);

        private bool Producing(Entity entity)
        {
            if (!EntityManager.HasComponent<C3ProductionReplicaState>(entity) ||
                !EntityManager.GetComponentData<C3ProductionReplicaState>(entity).QueueVisible) return false;
            foreach (C3ProductionReplicaEntry entry in EntityManager.GetBuffer<C3ProductionReplicaEntry>(entity))
                if (entry.Count > 0 || entry.Repeat) return true;
            return false;
        }

        private void AddResearch(C3WorldCatalogs catalogs, double tick, float2 center, ulong id, C3ResearchHostState running) =>
            badges.Add(new C3StatusBadge(center, C3StatusBadgeKind.Research,
                ResearchIcon(catalogs, running.Research), Percent(running.FinishTick > running.StartedTick
                    ? (tick - running.StartedTick) / (running.FinishTick - running.StartedTick) : 0),
                entity: id));

        private void AddProduction(Entity entity, ulong id, float2 center, C3WorldCatalogs catalogs,
            C3LocalEconomyState? economy)
        {
            C3ProductionReplicaState production = EntityManager.GetComponentData<C3ProductionReplicaState>(entity);
            C3ProductionReplicaEntry head =
                Head(EntityManager.GetBuffer<C3ProductionReplicaEntry>(entity).AsNativeArray());
            int stall = production.Stall switch
            {
                C3ProductionStall.Resources => ResourceIcon(MissingResource(catalogs, economy, head.Product)),
                C3ProductionStall.Population => BadgeIcon("hud-material://icons.nofarm"),
                C3ProductionStall.QuantityLimit => BadgeIcon("hud-material://icons.control.disableattack"),
                C3ProductionStall.Held => BadgeIcon("hud-material://icons.control.holdposition"),
                _ => -1
            };
            badges.Add(new C3StatusBadge(center, C3StatusBadgeKind.Production, ProductIcon(head.Product),
                Percent(production.ProgressRatio), (short)math.min(Math.Max(0, head.Count), short.MaxValue),
                head.Repeat, stall, entity: id));
        }

        // The head product with its own count, as its command card slot shows
        // it: the products behind it have their own slots.
        internal static C3ProductionReplicaEntry Head(NativeArray<C3ProductionReplicaEntry> entries)
        {
            foreach (C3ProductionReplicaEntry entry in entries)
                if (entry.Count > 0 || entry.Repeat) return entry;
            return default;
        }

        // The first resource the owner lacks for one more of the product.
        private C3ResourceKind MissingResource(C3WorldCatalogs catalogs, C3LocalEconomyState? economy, C3NationUnitId product)
        {
            if (economy == null) return C3ResourceKind.Food;
            price.Clear();
            C3EconomyRules.CurrentPrice(economy.Player, catalogs, product, price);
            C3PlayerResourceLedger ledger = economy.Resources;
            foreach (C3ResourceCost cost in price)
            {
                int have = cost.Kind switch
                {
                    C3ResourceKind.Food => ledger.Food,
                    C3ResourceKind.Wood => ledger.Wood,
                    C3ResourceKind.Stone => ledger.Stone,
                    C3ResourceKind.Gold => ledger.Gold,
                    C3ResourceKind.Iron => ledger.Iron,
                    _ => ledger.Coal
                };
                if (have < cost.Amount) return cost.Kind;
            }
            return C3ResourceKind.Food;
        }

        // A unit aboard Host, or on its way aboard when Coming.
        private struct PassengerKey : IComparable<PassengerKey>
        {
            public ulong Host;
            public uint Definition;
            public bool Coming;

            public int CompareTo(PassengerKey other) =>
                Host != other.Host ? Host.CompareTo(other.Host) : Definition.CompareTo(other.Definition);
        }

        // Each ferry's passengers and the units on their way aboard, as a
        // mine counts those inside and those coming.
        private void CollectPassengers(C3WorldCatalogs catalogs, uint inspectable, Camera camera, C3ClientFogView fogView)
        {
            if (passengerUnits.IsEmpty && boardingUnits.IsEmpty) return;
            using NativeArray<C3Interior> interiors = passengerUnits.ToComponentDataArray<C3Interior>(Allocator.Temp);
            using NativeArray<C3NationUnitIndex> types = passengerUnits.ToComponentDataArray<C3NationUnitIndex>(Allocator.Temp);
            using NativeArray<C3TransportBoarding> boarding = boardingUnits.ToComponentDataArray<C3TransportBoarding>(Allocator.Temp);
            using NativeArray<C3NationUnitIndex> boardingTypes = boardingUnits.ToComponentDataArray<C3NationUnitIndex>(Allocator.Temp);
            using NativeList<PassengerKey> keys = new(interiors.Length + boarding.Length, Allocator.Temp);
            for (int index = 0; index < interiors.Length; index++)
                if (types[index].IsResolved)
                    keys.Add(new PassengerKey { Host = interiors[index].HostEntityId, Definition = types[index].Value });
            for (int index = 0; index < boarding.Length; index++)
                if (boardingTypes[index].IsResolved)
                    keys.Add(new PassengerKey
                    {
                        Host = boarding[index].FerryEntityId, Definition = boardingTypes[index].Value, Coming = true
                    });
            keys.Sort();
            int start = 0;
            while (start < keys.Length)
            {
                int end = start;
                while (end < keys.Length && keys[end].Host == keys[start].Host) end++;
                AddTransport(catalogs, inspectable, camera, fogView, keys.AsArray(), start, end);
                start = end;
            }
        }

        private void AddTransport(C3WorldCatalogs catalogs, uint inspectable, Camera camera, C3ClientFogView fogView,
            NativeArray<PassengerKey> keys, int start, int end)
        {
            ulong hostId = keys[start].Host;
            if (receive == null || !receive.TryGetReplicaEntity(hostId, out Entity host) || !EntityManager.Exists(host) ||
                !EntityManager.HasComponent<C3NationUnitIndex>(host) || !EntityManager.HasComponent<LocalTransform>(host) ||
                !EntityManager.HasComponent<WorldEntityOwner>(host)) return;
            uint slot = EntityManager.GetComponentData<WorldEntityOwner>(host).SlotId.Value;
            C3NationUnitIndex index = EntityManager.GetComponentData<C3NationUnitIndex>(host);
            if (!Inspects(inspectable, slot) || !index.IsResolved || !Shows(showTransports, host, hostId) ||
                catalogs.NationUnits.DefinitionAt(index.BlobArrayIndex - 1).Definition.Transport is not
                    C3TransportDefinition transport) return;
            if (!Column(host, hostId, camera, fogView, out int column)) return;
            float2 center = huds[column].Base;
            C3ResearchHostState research = default;
            C3ClientReplicationReceiveSystem.EconomyOf(EntityManager, slot)?.Hosts.TryGetValue(hostId, out research);
            // In the unit panel's inside order (C3PassengerOrder), so both
            // list the types alike however they boarded.
            passengerTypes.Clear();
            int inside = 0, coming = 0;
            for (int key = start; key < end;)
            {
                int run = key, typeComing = 0;
                for (; run < end && keys[run].Definition == keys[key].Definition; run++)
                    if (keys[run].Coming) typeComing++;
                int typeInside = run - key - typeComing;
                passengerTypes.Add((catalogs.NationUnits.DefinitionAt((int)keys[key].Definition - 1).Id,
                    UnitIcon(catalogs, keys[key].Definition), (short)typeInside, (short)typeComing));
                inside += typeInside;
                coming += typeComing;
                key = run;
            }
            passengerComparison ??= (left, right) => passengerOrder.Compare(left.Id, right.Id);
            passengerTypes.Sort(passengerComparison);
            int first = passengers.Length;
            foreach ((C3NationUnitId _, int icon, short count, short typeComing) in passengerTypes)
                passengers.Add(new C3PassengerCount(icon, count, typeComing));
            badges.Add(new C3StatusBadge(center, C3StatusBadgeKind.Transport, -1, inside: (short)inside,
                coming: (short)coming,
                seats: (short)(transport.Capacity + research.AddedTransport), firstPassenger: first,
                passengerTypes: (byte)math.min(passengers.Length - first, byte.MaxValue), entity: hostId));
        }

        private int BadgeIcon(string source)
        {
            if (badgeIcons.TryGetValue(source, out int index)) return index;
            index = state.BadgeIcons.Count;
            state.BadgeIcons.Add(source);
            badgeIcons.Add(source, index);
            return index;
        }

        private int ResearchIcon(C3WorldCatalogs catalogs, C3ResearchIndex research)
        {
            if (researchIcons.TryGetValue(research.Value, out int index)) return index;
            C3ResearchId id = catalogs.Match.ResearchOrNone(research);
            index = BadgeIcon(catalog!.ResolveResearchIcon(id.ResearchSid.ToString()));
            researchIcons.Add(research.Value, index);
            return index;
        }

        private int ProductIcon(C3NationUnitId product)
        {
            if (productIcons.TryGetValue(product, out int index)) return index;
            index = BadgeIcon(catalog!.ResolveObjectIcon(product.ObjectSid.ToString(), isBuilding: false));
            productIcons.Add(product, index);
            return index;
        }

        private int ResourceIcon(C3ResourceKind kind)
        {
            if (resourceIcons.TryGetValue(kind, out int index)) return index;
            index = BadgeIcon("hud-material://icons.res." + ((int)kind + 1));
            resourceIcons.Add(kind, index);
            return index;
        }

        private int UnitIcon(C3WorldCatalogs catalogs, uint blobIndex)
        {
            if (unitIcons.TryGetValue(blobIndex, out int index)) return index;
            C3NationUnitId id = catalogs.NationUnits.DefinitionAt((int)blobIndex - 1).Id;
            index = BadgeIcon(catalog!.ResolveObjectIcon(id.ObjectSid.ToString(), isBuilding: false));
            unitIcons.Add(blobIndex, index);
            return index;
        }

        // Each group's mode against the badge key, read only while held, so
        // every chord with its modifier keeps working.
        private void ReadBadgeModes()
        {
            hoveredId = playerView?.CursorEntity?.Value ?? 0;
            if (settings == null)
            {
                showMines = showTransports = showProduction = showUpgrades = BadgeShow.All;
                return;
            }
            C3Runtime.C3SettingsValues values = settings.Effective;
            bool held = hotkeys != null && UnityEngine.InputSystem.Keyboard.current is { } keyboard &&
                hotkeys.HeldThroughCommands("interface:badges", keyboard);
            showMines = Shows(values.MineBadges, held);
            showTransports = Shows(values.TransportBadges, held);
            showProduction = Shows(values.ProductionBadges, held);
            showUpgrades = Shows(values.UpgradeBadges, held);
        }

        internal enum BadgeShow : byte { None, Hover, All }

        internal static BadgeShow Shows(C3Runtime.C3WorldBadgeMode mode, bool held) => mode switch
        {
            C3Runtime.C3WorldBadgeMode.Always => BadgeShow.All,
            C3Runtime.C3WorldBadgeMode.ShowOnHover => held ? BadgeShow.All : BadgeShow.Hover,
            C3Runtime.C3WorldBadgeMode.HoldToShow => held ? BadgeShow.All : BadgeShow.None,
            C3Runtime.C3WorldBadgeMode.HoldToHide => held ? BadgeShow.None : BadgeShow.All,
            _ => BadgeShow.None
        };

        // A hover group shows over the object under the cursor and over the
        // selected ones.
        private bool Shows(BadgeShow show, Entity entity, ulong id) => show == BadgeShow.All ||
            show == BadgeShow.Hover && (id == hoveredId || EntityManager.HasComponent<C3Selected>(entity) &&
                EntityManager.IsComponentEnabled<C3Selected>(entity));

        // The slots whose mines the HUD details (C3SelectionUiSystem's
        // CanInspectCommands): every one for a spectator, else the controlled
        // ones and, unless the player turned allies' badges off, those whose
        // economy the server shares.
        private uint InspectableSlots()
        {
            if (!localPlayers.TryGetSingleton(out C3LocalPlayer local)) return 0;
            if (local.IsSpectator) return uint.MaxValue;
            uint mask = local.Controls.Mask;
            if (settings?.Effective.AlliedBadges == false) return mask;
            for (uint slot = 1; slot <= C3ControlSet.MaximumSlot; slot++)
                if (C3ClientReplicationReceiveSystem.EconomyOf(EntityManager, slot) != null)
                    mask |= 1u << (int)(slot - 1);
            return mask;
        }

        private void ForgetVanished()
        {
            using NativeArray<Entity> current = deposits.ToEntityArray(Allocator.Temp);
            using NativeParallelHashMap<Entity, float> kept = new(current.Length, Allocator.Temp);
            foreach (Entity entity in current)
                if (alphas.TryGetValue(entity, out float alpha)) kept.Add(entity, alpha);
            alphas.Clear();
            foreach (var pair in kept) alphas.Add(pair.Key, pair.Value);
        }

        private struct BadgeCandidate
        {
            public Entity Entity;
            public ulong Id;
            public uint Slot;
        }

        // The complete buildings of inspected owners whose research at work
        // or production queue their group shows: the rest show no badge, and
        // most buildings are the rest. As Shows and Producing.
        [BurstCompile]
        private partial struct CollectBadgeCandidatesJob : IJobEntity
        {
            public uint Inspectable;
            public BadgeShow Upgrades, Production;
            public ulong HoveredId;
            [ReadOnly] public NativeParallelHashSet<ulong> WorkingHosts;
            [ReadOnly] public ComponentLookup<C3Selected> Selected;
            [ReadOnly] public ComponentLookup<C3ProductionReplicaState> Queues;
            [ReadOnly] public BufferLookup<C3ProductionReplicaEntry> Entries;
            public NativeList<BadgeCandidate> Candidates;

            private void Execute(Entity entity, in C3ConstructionSite site, in WorldEntityIdentity identity,
                in WorldEntityOwner owner)
            {
                uint slot = owner.SlotId.Value;
                ulong id = identity.Id.Value;
                if (!Inspects(Inspectable, slot) || site.Status != C3ConstructionStatus.Complete) return;
                if (Shows(Upgrades, entity, id) && WorkingHosts.Contains(id) ||
                    Shows(Production, entity, id) && Producing(entity))
                    Candidates.Add(new BadgeCandidate { Entity = entity, Id = id, Slot = slot });
            }

            private bool Shows(BadgeShow show, Entity entity, ulong id) => show == BadgeShow.All ||
                show == BadgeShow.Hover && (id == HoveredId || Selected.HasComponent(entity) && Selected.IsComponentEnabled(entity));

            private bool Producing(Entity entity)
            {
                if (!Queues.TryGetComponent(entity, out C3ProductionReplicaState state) || !state.QueueVisible ||
                    !Entries.TryGetBuffer(entity, out DynamicBuffer<C3ProductionReplicaEntry> entries)) return false;
                foreach (C3ProductionReplicaEntry entry in entries)
                    if (entry.Count > 0 || entry.Repeat) return true;
                return false;
            }
        }

        [BurstCompile]
        private partial struct CollectMineCountsJob : IJobEntity
        {
            public uint Inspectable;
            public NativeParallelHashMap<ulong, C3MineAvailability> Counts;
            // Every mine, or only the hovered and the selected ones.
            public bool All;
            public ulong HoveredId;
            [ReadOnly] public ComponentLookup<C3Selected> Selected;

            private void Execute(Entity entity, in C3MineAvailability mine, in C3ConstructionSite site,
                in WorldEntityIdentity identity, in WorldEntityOwner owner, in C3LifeState life)
            {
                uint slot = owner.SlotId.Value;
                // A ruin keeps its mine's availability yet shows no count.
                if (!life.IsAlive || site.Status != C3ConstructionStatus.Complete || mine.Capacity == 0 ||
                    slot is < 1 or > C3ControlSet.MaximumSlot || (Inspectable & (1u << (int)(slot - 1))) == 0)
                    return;
                if (!All && identity.Id.Value != HoveredId &&
                    !(Selected.HasComponent(entity) && Selected.IsComponentEnabled(entity))) return;
                Counts.TryAdd(identity.Id.Value, mine);
            }
        }

        [BurstCompile]
        private partial struct CollectIconsJob : IJobEntity
        {
            public bool Unknown;
            public bool Geology;
            public C3ClientFogView Fog;
            public float4x4 ViewProjection;
            public float3 Camera;
            public float MaxDistance;
            public float FadeIn;
            public float FadeOut;
            public float2 Margin;
            [ReadOnly] public NativeArray<Rect> Uvs;
            public NativeParallelHashMap<Entity, float> Alphas;
            public NativeList<C3ResourceIcon> Icons;

            private void Execute(Entity entity, in C3ResourceDeposit deposit, in LocalTransform transform,
                in C3EntitiesGraphicsBinding binding)
            {
                Alphas.TryGetValue(entity, out float alpha);
                bool inSight = !Unknown && Fog.IsVisible(transform.Position.xz);
                alpha = Fade(alpha, inSight || Geology, FadeIn, FadeOut);
                Alphas[entity] = alpha;
                if (alpha <= 0f ||
                    !Place(binding.GroundedTransform(transform).Position, ViewProjection, Camera, MaxDistance, Margin,
                        out float2 center, out float near)) return;
                Rect uv = Uvs[(int)deposit.Kind - 1];
                if (uv.width <= 0f) return;
                Icons.Add(new C3ResourceIcon(center, uv, alpha * near * Blend(inSight, Geology)));
            }
        }

        // A deposit only geology reveals draws at half opacity.
        internal static float Blend(bool inSight, bool geology) => !inSight && geology ? 0.5f : 1f;

        // In over 0.75 s while the deposit is in sight, out over 0.5 s once
        // it is not; steps are fractions of a full fade.
        internal static float Fade(float alpha, bool visible, float fadeIn, float fadeOut) =>
            visible ? math.min(1f, alpha + fadeIn) : math.max(0f, alpha - fadeOut);

        // The world point an icon centres on, for a deposit at a position.
        internal static float3 Anchor(float3 position) => position + new float3(0f, TerrainOffset, 0f);

        // The original's placement for a deposit at a position: the icon
        // centre as a viewport fraction (y down) and its near fade, or false
        // when out of range or the anchor is further off the view than margin
        // (NDC units); a nearer one goes off the view with its deposit.
        internal static bool Place(float3 position, float4x4 viewProjection, float3 camera, float maxDistance,
            float2 margin, out float2 center, out float near)
        {
            center = default;
            near = 0f;
            float3 anchor = Anchor(position);
            float distance = math.distance(anchor, camera);
            if (distance < MinDistance || distance > maxDistance) return false;
            float4 clip = math.mul(viewProjection, new float4(anchor, 1f));
            if (clip.w <= 0f || math.any(math.abs(clip.xy) > clip.w * (1f + margin))) return false;
            float2 viewport = clip.xy / clip.w * .5f + .5f;
            center = new float2(viewport.x, 1f - viewport.y);
            near = math.saturate((distance - MinDistance) / (MidDistance - MinDistance));
            return true;
        }
    }
}
