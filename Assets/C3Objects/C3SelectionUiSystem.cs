// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3Gameplay;
using C3Runtime;
using C3World;
using C3UI.Assets;
using C3UI.Controls;
using C3UI.Localization;
using C3UI.Screens.UnitControl;
using Unity.Collections;
using Unity.Burst;
using Unity.Entities;
using UnityEngine;
using Unity.Mathematics;
using Unity.Transforms;
using C3Replication;

namespace C3Objects
{
    [DisableAutoCreation]
    [UpdateInGroup(typeof(PresentationSystemGroup))]
    [UpdateAfter(typeof(C3SelectionSystem))]
    [UpdateBefore(typeof(Unity.Rendering.EntitiesGraphicsSystem))]
    public partial class C3SelectionUiSystem : SystemBase
    {
        private C3HotkeyBinding[]? lastHotkeys;
        private C3InspectionMode lastInspectionMode;
        private EntityQuery selectedRoots;
        private EntityQuery definitionCatalog;
        private EntityQuery resourceStates;
        private EntityQuery initialBuilderPanelCandidates;
        private C3LocalEconomyState? lastEconomyState;
        private uint lastInspectionResourceRevision;
        private C3UnitControlLocalization? localization;
        internal C3UiAssetCatalog? iconCatalog;
        private string? gameRoot;
        private bool localizationLoaded;
        private string localizationLocale;
        internal readonly List<Entity> selected = new();
        internal UnitControlView? unitControl;
        private Entity representative;
        private int representativeHitPoints = int.MinValue;
        private bool representativeHealthVisible;
        private EntityQuery selectionView;
        private int lastSelectionVersion = int.MinValue;
        internal Func<bool> patrolEnabled = () => false;
        private bool lastPatrolEnabled;
        private int lastSelectedOrderVersion = int.MinValue;
        private EntityQuery localPlayers;
        private uint lastResourceRevision;
        private int lastPredictionVersion;
        private bool hadResourceState;
        private (int Wood, int Food, int Stone, int Gold, int Iron, int Coal) formattedResourceAmounts;
        private IReadOnlyList<string>? formattedResources;
        private SelectionFacts representativeFacts;
        private EntityQuery changedPolicies;
        private EntityQuery changedGuardState;
        private EntityQuery changedKills;
        private int selectionKills;
        // Set by OnUpdate when neither membership nor a stance changed since the
        // last census, so a representative refresh reuses the roster.
        private bool reuseCensus;
        private float nextRepresentativeRefresh;
        private UnitControlState? appliedState;
        private readonly List<(int Command, C3NationUnitId Product)> productionMeters = new();
        // The hold command's cell and the squad whose hold curve it shows, or -1.
        private (int Command, C3SquadRuntime Squad) holdMeter = (-1, default);
        private readonly HashSet<C3NationUnitId> overflowingMenus = new();
        private C3MineAvailability lastMineAvailability;
        private readonly List<(C3NationUnitIndex Definition, int Count)> mineTypes = new();
        private (C3NationUnitIndex Definition, int Count)[] lastMineTypes = Array.Empty<(C3NationUnitIndex, int)>();
        private int lastMineOccupants;
        private bool hadMineAvailability;
        private bool hadResearchActive;
        private (int, int, int) lastTransportFacts;
        private readonly List<Entity> transports = new();
        private readonly HashSet<ulong> transportIds = new();
        private EntityQuery interiorUnits;
        private C3ConstructionStatus? lastConstructionStatus;
        private bool ownsSelectionQueries;
        private C3SelectionSpatialIndexSystem formationIndex;
        private readonly HashSet<Entity> formationCandidates = new();
        private readonly Dictionary<string, int> formationTroopCounts = new();
        private Entity formationLeader;
        private C3FormationRecruitment? formationProfile;
        private bool formationDrummer;
        private int formationSizeDecrease;
        private int selectedFormationShape = -1;
        private int formationMaximumDecrease;
        private bool formationSizeChanged;
        // Per gameplay definition (blob index): its recruitment profile as a
        // free leader, and per definition and formation the profile of a squad
        // member; names and icons of roster entries.
        private readonly Dictionary<int, C3FormationRecruitment?> leaderProfiles = new();
        private readonly Dictionary<(int Definition, int Formation), C3FormationRecruitment?> memberProfiles = new();
        private readonly Dictionary<int, (string Name, string Icon, string TypeSid)> definitionTexts = new();
        private readonly List<string> countTexts = new();
        private readonly Dictionary<C3ResearchId, C3ResearchHostState> activeResearch = new();
        // The research cells a click would start on a selected host, by command id.
        private readonly HashSet<string> startableResearch = new();
        private readonly List<(ulong Squad, string Key, TypeProjection Projection, PlayerSlotId Owner, (int, int) Order)> rosterTypes = new();
        private static readonly Unity.Profiling.ProfilerMarker BuildStateMarker = new("C3.SelectionUi.BuildState");
        private static readonly Unity.Profiling.ProfilerMarker FormationMarker = new("C3.SelectionUi.Formations");
        private static readonly Unity.Profiling.ProfilerMarker ApplyMarker = new("C3.SelectionUi.Apply");

        public void ChangeFormationSize(int decrease)
        {
            formationSizeDecrease = math.clamp(formationSizeDecrease + decrease, 0, formationMaximumDecrease);
            formationSizeChanged = true;
        }

        public void SelectFormationShape(int shape)
        {
            selectedFormationShape = shape;
            formationSizeChanged = true;
        }

        public C3PlayerFormationChoice FormationChoice => new(selectedFormationShape, formationSizeDecrease);

        // A followed replay player's choice, as their panel showed it.
        public void FollowFormationChoice(C3PlayerFormationChoice choice)
        {
            if (choice.Equals(FormationChoice)) return;
            selectedFormationShape = choice.Shape;
            formationSizeDecrease = choice.Decrease;
            formationSizeChanged = true;
        }
        // A rejoin resumes the choice once the restored selection names its officer.
        private C3PlayerFormationChoice? restoredFormation;
        public void RestoreFormation(C3PlayerFormationChoice choice) => restoredFormation = choice;

        private UnitControlView UnitControl => unitControl ??
            throw new InvalidOperationException("selection UI is not configured");

        // The world's own until a presentation configures its HUD's.
        internal C3UiText? text;

        private C3UiText Text => text ?? throw new InvalidOperationException("selection UI is not configured");

        // The HUD icon of a ping's item, as its cell shows it; empty for a
        // command or plan, or before the interface is configured.
        internal string PingIcon(C3PingAction action, string item) => iconCatalog == null || item.Length == 0
            ? string.Empty
            : action switch
            {
                C3PingAction.Research => iconCatalog.ResolveResearchIcon(item),
                C3PingAction.Build => iconCatalog.ResolveObjectIcon(item, isBuilding: true),
                C3PingAction.Produce => iconCatalog.ResolveObjectIcon(item, isBuilding: false),
                _ => string.Empty
            };

        private C3UiAssetCatalog IconCatalog => iconCatalog ??
            throw new InvalidOperationException("selection UI is not configured");

        internal C3Process? process;

        private C3Process Process => process ??
            throw new InvalidOperationException("selection UI is not configured");

        internal void Configure(
            C3Process sourceProcess,
            string sourceGameRoot,
            UnitControlView sourceUnitControl,
            C3Runtime.C3AddonSet? addons = null,
            Func<bool>? patrolAvailable = null)
        {
            patrolEnabled = patrolAvailable ?? (() =>
                World.GetExistingSystemManaged<C3ClientContentStreamingSystem>()?.Bootstrap?.Patrol == true);
            gameRoot = !string.IsNullOrWhiteSpace(sourceGameRoot)
                ? sourceGameRoot
                : throw new ArgumentException(
                    "The game root is empty.",
                    nameof(sourceGameRoot));
            if (process != null) process.Install.Overrides.Changed -= RefreshIcons;
            process = sourceProcess;
            text = sourceUnitControl.Text;
            process.Install.Overrides.Changed += RefreshIcons;
            localization = null;
            iconCatalog = C3UiAssetCatalog.Load(Process, gameRoot, addons);
            progressInterval = C3InterfaceAssetCatalog.Load(Process, gameRoot, addons).ProgressSeconds;
            localizationLoaded = false;
            EnsureLocalization();
            selected.Clear();
            representative = Entity.Null;
            representativeHitPoints = int.MinValue;
            representativeHealthVisible = false;
            unitControl = sourceUnitControl;
            lastSelectionVersion = int.MinValue;
            lastSelectedOrderVersion = int.MinValue;
            lastResourceRevision = 0;
            hadResourceState = false;
            formattedResources = null;
            representativeFacts = default;
            nextRepresentativeRefresh = 0;
            appliedState = null;
            productionMeters.Clear();
            holdMeter = (-1, default);
            lastMineAvailability = default;
            lastMineTypes = Array.Empty<(C3NationUnitIndex, int)>();
            lastMineOccupants = 0;
            hadMineAvailability = false;
            lastTransportFacts = default;
            lastConstructionStatus = null;
            nextHudRefresh = 0;
            shownPlanRevision = -1;
            definitionTexts.Clear();
            formationIcons.Clear();
        }

        // The player this client joined as; empty before the join and
        // without a primary slot for a spectator.
        private C3LocalPlayer LocalPlayer =>
            localPlayers.TryGetSingleton(out C3LocalPlayer local) ? local : default;

        protected override void OnCreate()
        {
            if (World.GetExistingSystemManaged<C3ClientRootsSystem>() is { } roots)
            {
                process = roots.Process;
                text = roots.Text;
            }
            localPlayers = GetEntityQuery(ComponentType.ReadOnly<C3LocalPlayer>());
            interiorUnits = GetEntityQuery(ComponentType.ReadOnly<C3Interior>(),
                ComponentType.ReadOnly<C3NationUnitIndex>());
            CreateCensus();
            CreateHudQueries();
            CreatePlanQueries();
            CreateFormationQueries();
            formationIndex = World.GetOrCreateSystemManaged<C3SelectionSpatialIndexSystem>();
            selectedRoots = EntityManager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[]
                {
                    ComponentType.ReadOnly<C3MapObject>(),
                    ComponentType.ReadOnly<C3Selectable>(),
                    ComponentType.ReadOnly<C3Selected>(),
                    ComponentType.ReadOnly<C3Health>(),
                    ComponentType.ReadOnly<C3NationUnitIndex>()
                },
                Options = EntityQueryOptions.IgnoreComponentEnabledState
            });
            // A stance command may target only part of a mixed selection.
            changedPolicies = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3MapObject, C3Selectable, C3Selected, C3CombatPolicy>()
                .WithOptions(EntityQueryOptions.IgnoreComponentEnabledState)
                .Build(this);
            changedPolicies.SetChangedVersionFilter(ComponentType.ReadOnly<C3CombatPolicy>());
            // Guard is replicated independently of the combat policy.
            changedGuardState = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3MapObject, C3Selectable, C3Selected, C3ReplicaCombat>()
                .Build(this);
            changedGuardState.SetChangedVersionFilter(ComponentType.ReadOnly<C3ReplicaCombat>());
            changedKills = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3MapObject, C3Selectable, C3Selected, C3UnitKillCount>()
                .Build(this);
            changedKills.SetChangedVersionFilter(ComponentType.ReadOnly<C3UnitKillCount>());
            definitionCatalog = GetEntityQuery(
                ComponentType.ReadOnly<C3NationUnitCatalogReference>());
            resourceStates = GetEntityQuery(
                ComponentType.ReadOnly<C3LocalPlayerResourceState>());
            initialBuilderPanelCandidates = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3MapObject, C3Selectable, C3Health,
                    C3NationUnitIndex,
                    WorldEntityOwner>()
                .WithPresent<C3Selected>()
                .Build(this);
            selectionView = GetEntityQuery(ComponentType.ReadOnly<C3SelectionView>());
            ownsSelectionQueries = true;
        }

        protected override void OnDestroy()
        {
            Dependency.Complete();
            DisposeHud();
            DisposeFormations();
            DisposeCensus();
            if (process != null) process.Install.Overrides.Changed -= RefreshIcons;
            if (ownsSelectionQueries)
            {
                selectedRoots.Dispose();
                ownsSelectionQueries = false;
            }

            selected.Clear();
        }

        internal void PrepareInitialBuilderPanel()
        {
            using NativeArray<Entity> entities = initialBuilderPanelCandidates
                .ToEntityArray(Allocator.Temp);
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
            foreach (Entity entity in entities)
            {
                if (!LocalPlayer.Controls.Contains(
                        EntityManager.GetComponentData<WorldEntityOwner>(entity).SlotId) ||
                    !catalogs.Construction.TryGetMenu(
                        C3WorldCatalogAccess.IdOf(EntityManager, entity),
                        out IReadOnlyList<C3ConstructionMenuSlot>? menu) ||
                    menu.Count == 0)
                {
                    continue;
                }

                TryGetLocalResourceState(
                    out C3LocalPlayerResourceState resources);
                IReadOnlyList<string> resourceStrings = ResourceStrings(resources);
                // Build the first command panel while the loading screen is
                // visible without changing selection state.
                UnitControl.Apply(BuildState(
                    new[] { entity },
                    resourceStrings,
                    out _,
                    requireSelected: false));
                UnitControl.Apply(UnitControlState.Empty(resourceStrings));
                return;
            }
        }

        private void RefreshIcons()
        {
            if (gameRoot == null || iconCatalog == null) return;
            progressInterval = C3InterfaceAssetCatalog.Load(Process, gameRoot, iconCatalog.Addons).ProgressSeconds;
            if (!iconCatalog.HasAssetChanges()) return;
            iconCatalog = C3UiAssetCatalog.Load(Process, gameRoot, iconCatalog.Addons);
            formationIcons.Clear();
            lastSelectionVersion = int.MinValue;
            nextHudRefresh = 0;
        }

        protected override void OnUpdate()
        {
            bool localizationChanged = EnsureLocalization();
            C3HotkeyBinding[] hotkeys = Process.Settings.Current.Hotkeys;
            bool hotkeysChanged = hotkeys != lastHotkeys;
            bool inspectionChanged = lastInspectionMode != Process.Settings.Effective.InspectionMode;
            lastInspectionMode = Process.Settings.Effective.InspectionMode;
            lastHotkeys = hotkeys;
            bool hudRefresh = UnityEngine.Time.time >= nextHudRefresh;
            UpdateGameTime();
            bool townCentreCountsChanged = UpdateHudStatus() && appliedState != null &&
                appliedState.Commands.Any(command => command.Id == "select:idlepeasants");
            UpdateReload();
            UpdateHoldProgress();
            int selectionVersion = SelectionVersion();
            int selectedOrderVersion = selectedRoots
                .GetCombinedComponentOrderVersion(includeEntityType: false);
            bool patrolAvailable = patrolEnabled();
            bool patrolChanged = patrolAvailable != lastPatrolEnabled;
            lastPatrolEnabled = patrolAvailable;
            bool selectionChanged = patrolChanged || selectionVersion != lastSelectionVersion ||
                selectedOrderVersion != lastSelectedOrderVersion;
            // Refreshed before anything walks the selection: a selected
            // replica despawned this frame can still exist as a husk of
            // cleanup components (C3NavigationObstacleApplied until the
            // obstacle system's next update), with none of its data.
            if (selectionChanged)
            {
                bool membersChanged = RefreshSelectedCache();
                selectionChanged = patrolChanged || membersChanged || selectionVersion != lastSelectionVersion;
                lastSelectionVersion = selectionVersion;
                lastSelectedOrderVersion = selectedOrderVersion;
            }
            bool hasResourceState = TryGetLocalResourceState(
                out C3LocalPlayerResourceState resourceState);
            bool resourceDisplayReady = hasResourceState &&
                World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>() is not { IsReady: false };
            bool editing = SystemAPI.TryGetSingleton(out C3MatchTime matchTime) && matchTime.IsEditing != 0;
            // A spectator watching everyone has no population or idle units.
            UnitControl.ShowEconomy(resourceDisplayReady && !editing,
                side: !LocalPlayer.IsSpectator || LocalPlayer.PrimarySlot.IsValid);
            IReadOnlyList<string> displayedResources = resourceDisplayReady
                ? ResourceStrings(resourceState)
                : appliedState?.Resources ?? UnitControlState.DefaultResources();
            var economy = OwnerEconomy(representative);
            bool researchActive = false;
            if (economy != null && representative != Entity.Null && EntityManager.Exists(representative) &&
                EntityManager.HasComponent<C3Building>(representative))
                foreach (Entity entity in selected)
                    researchActive |= EntityManager.Exists(entity) && ResearchBusy(entity, economy);
            // The rebuild after the last research ends shows the free host again.
            uint inspectionResourceRevision = economy?.Resources.Revision ?? 0;
            bool economyChanged = !ReferenceEquals(economy, lastEconomyState) || researchActive || hadResearchActive ||
                inspectionResourceRevision != lastInspectionResourceRevision;
            lastInspectionResourceRevision = inspectionResourceRevision;
            hadResearchActive = researchActive;
            int predictionVersion = Predictions?.Version ?? 0;
            // A prediction answers a click: the panel shows it at once.
            bool predictionsChanged = predictionVersion != lastPredictionVersion;
            lastPredictionVersion = predictionVersion;
            bool resourcesChanged = hasResourceState != hadResourceState ||
                (hasResourceState &&
                 resourceState.Revision != lastResourceRevision) || predictionsChanged;
            bool hasMineAvailability = representative != Entity.Null &&
                EntityManager.Exists(representative) &&
                EntityManager.HasComponent<C3MineAvailability>(representative);
            C3MineAvailability mineAvailability = hasMineAvailability
                ? EntityManager.GetComponentData<C3MineAvailability>(representative)
                : default;
            bool mineAvailabilityChanged =
                hasMineAvailability != hadMineAvailability ||
                (hasMineAvailability &&
                 (mineAvailability.OccupantCount !=
                      lastMineAvailability.OccupantCount ||
                  mineAvailability.Capacity != lastMineAvailability.Capacity || MineTypesChanged()));
            (int, int, int) transportFacts = TransportFacts(representative);
            bool transportChanged = transportFacts != lastTransportFacts;
            lastTransportFacts = transportFacts;
            C3ConstructionStatus? constructionStatus = representative != Entity.Null &&
                EntityManager.Exists(representative) && EntityManager.HasComponent<C3ConstructionSite>(representative)
                ? EntityManager.GetComponentData<C3ConstructionSite>(representative).Status : null;
            bool constructionChanged = constructionStatus != lastConstructionStatus;

            // Units dying or spawning anywhere change the order version alone:
            // the panel waits for the HUD cadence unless the selection changed
            // or a squad prediction (a click that forms or disbands) did.
            UpdateFormations(selectionChanged || predictionsChanged);
            // A spectator has no units to group.
            UpdateControlGroups(hudRefresh || selectionChanged,
                shown: !editing && !LocalPlayer.IsSpectator && Process.Settings.Effective.ShowControlGroups);
            UnitControl.ShowSquads(Process.Settings.Effective.ShowSquads);
            // What a plan item's click can make follows the selection.
            if (selectionChanged) RefreshPlans();
            UpdatePlans();

            // The roster follows selection changes; the displayed representative
            // follows the original's GUI progress cadence, not a walk of the selection.
            bool killsChanged = selectionChanged || !changedKills.IsEmpty;
            if (killsChanged)
            {
                selectionKills = 0;
                foreach (Entity entity in selected)
                    if (EntityManager.HasComponent<C3UnitKillCount>(entity))
                        selectionKills = checked(selectionKills + EntityManager.GetComponentData<C3UnitKillCount>(entity).Value);
            }
            bool stanceChanged = !selectionChanged && selected.Count > 0 && !changedPolicies.IsEmpty;
            bool guardChanged = !selectionChanged && GuardShortcut.HasValue && !changedGuardState.IsEmpty &&
                censusSummary.Value.Guarding != selected.Any(entity =>
                    EntityManager.HasComponent<C3ReplicaCombat>(entity) &&
                    EntityManager.GetComponentData<C3ReplicaCombat>(entity).Guarding);
            bool representativeChanged = guardChanged || stanceChanged || hotkeysChanged || inspectionChanged || localizationChanged;
            if (UnityEngine.Time.time >= nextRepresentativeRefresh)
            {
                nextRepresentativeRefresh = UnityEngine.Time.time + progressInterval;
                SelectionFacts facts = ObserveRepresentative();
                representativeChanged |= !facts.Equals(representativeFacts);
                representativeFacts = facts;
            }

            // Mixed selections have a roster and combat buttons, not recruitment controls.
            // A squad click (create or disband) keeps the same troops
            // selected and changes their squads: the panel recounts on that
            // frame, not on the HUD cadence or when the server's records land.
            bool formationRefresh = (selectionChanged || predictionsChanged || appliedState == null ||
                    appliedState.ShowSelectedUnitInfo) &&
                (selectionChanged || predictionsChanged || hudRefresh || formationSizeChanged);
            if (formationRefresh)
                using (FormationMarker.Auto()) RefreshFormationAvailability();
            formationSizeChanged = false;
            bool marketRefresh = marketChanged || marketShown && MarketRatesChanged();
            marketChanged = false;
            bool healthChanged = representativeHealthVisible &&
                (!EntityManager.Exists(representative) ||
                 !EntityManager.HasComponent<C3Health>(representative) ||
                 EntityManager.GetComponentData<C3Health>(representative)
                     .CurrentHitPoints != representativeHitPoints);
            bool needsUnitPanel = appliedState == null || appliedState.ShowSelectedUnitInfo;
            if (!(formationRefresh && formationLeader != Entity.Null) && !representativeChanged && !selectionChanged &&
                !healthChanged && !killsChanged && !predictionsChanged && !mineAvailabilityChanged && !transportChanged &&
                !constructionChanged && !marketRefresh && !townCentreCountsChanged &&
                !((resourcesChanged || economyChanged) && needsUnitPanel))
            {
                if (appliedState != null && (resourcesChanged || !SameItems(appliedState.Resources, displayedResources)))
                {
                    appliedState = appliedState.WithResources(displayedResources);
                    UnitControl.ApplyResources(appliedState);
                }
                lastEconomyState = economy;
                hadResourceState = hasResourceState;
                lastResourceRevision = resourceState.Revision;
                UpdateProductionProgress();
                return;
            }

            IReadOnlyList<string> resources = displayedResources;
            reuseCensus = !selectionChanged && !predictionsChanged && !stanceChanged && !guardChanged &&
                appliedState != null;
            chunkCensus = true;
            UnitControlState state;
            bool homogeneous;
            marketShown = false;
            using (BuildStateMarker.Auto())
                state = BuildState(
                    selected,
                    resources,
                    out homogeneous,
                    requireSelected: true);
            reuseCensus = false;
            chunkCensus = false;
            lastConstructionStatus = representative != Entity.Null &&
                EntityManager.HasComponent<C3ConstructionSite>(representative)
                ? EntityManager.GetComponentData<C3ConstructionSite>(representative).Status : null;
            representativeHealthVisible = homogeneous;
            representativeHitPoints = representativeHealthVisible
                ? EntityManager.GetComponentData<C3Health>(representative)
                    .CurrentHitPoints
                : int.MinValue;
            lastEconomyState = economy;
            hadResourceState = hasResourceState;
            lastResourceRevision = resourceState.Revision;
            hadMineAvailability = representative != Entity.Null &&
                EntityManager.HasComponent<C3MineAvailability>(representative);
            lastMineAvailability = hadMineAvailability
                ? EntityManager.GetComponentData<C3MineAvailability>(representative)
                : default;
            lastMineOccupants = hadMineAvailability ? SumMineTypes(selected) : 0;
            lastMineTypes = hadMineAvailability ? mineTypes.ToArray() : Array.Empty<(C3NationUnitIndex, int)>();
            appliedState = state;
            using (ApplyMarker.Auto()) UnitControl.Apply(state);
            UpdateProductionProgress();
        }

        private bool MineTypesChanged()
        {
            if (SumMineTypes(selected) != lastMineOccupants || mineTypes.Count != lastMineTypes.Length) return true;
            for (int index = 0; index < mineTypes.Count; index++)
                if (mineTypes[index].Definition.Value != lastMineTypes[index].Definition.Value ||
                    mineTypes[index].Count != lastMineTypes[index].Count) return true;
            return false;
        }

        // The panel sums the occupants of every selected mine by type: those
        // still inside, so each count drops as an occupant actually goes out.
        // Returns the occupants.
        private int SumMineTypes(IReadOnlyList<Entity> selection)
        {
            mineTypes.Clear();
            int occupants = 0;
            foreach (Entity entity in selection)
            {
                if (!EntityManager.Exists(entity) || !EntityManager.HasComponent<C3MineAvailability>(entity) ||
                    !EntityManager.HasBuffer<C3MineOccupantType>(entity)) continue;
                occupants += EntityManager.GetComponentData<C3MineAvailability>(entity).OccupantCount;
                foreach (C3MineOccupantType type in EntityManager.GetBuffer<C3MineOccupantType>(entity))
                {
                    int index = 0;
                    while (index < mineTypes.Count && mineTypes[index].Definition.Value != type.Definition.Value) index++;
                    if (index == mineTypes.Count) mineTypes.Add((type.Definition, type.Count));
                    else mineTypes[index] = (type.Definition, mineTypes[index].Count + type.Count);
                }
            }
            mineTypes.Sort(static (left, right) => left.Definition.Value.CompareTo(right.Definition.Value));
            return occupants;
        }

        private struct SelectionFacts : IEquatable<SelectionFacts>
        {
            public Entity Entity;
            public C3ProductionReplicaState Production;
            public bool HasProduction;
            public C3SquadRuntime Squad;
            public C3CombatPolicyFlags Policy;
            public bool Guarding;
            public int Shield;
            public byte Gate;
            public bool Controlled;
            public bool InspectCommands;
            public int Fish;

            public bool Equals(SelectionFacts other) =>
                Entity == other.Entity && HasProduction == other.HasProduction &&
                Production.Product.Equals(other.Production.Product) &&
                Production.Tick == other.Production.Tick &&
                Production.QueueVisible == other.Production.QueueVisible &&
                Squad.SquadId == other.Squad.SquadId && Squad.FormationDefinitionId == other.Squad.FormationDefinitionId &&
                Squad.SlotIndex == other.Squad.SlotIndex && Squad.RosterIndex == other.Squad.RosterIndex &&
                Squad.DamageBonus == other.Squad.DamageBonus && Squad.ShieldBonus == other.Squad.ShieldBonus &&
                Squad.HoldAnchorTick == other.Squad.HoldAnchorTick && Squad.HoldAccrued == other.Squad.HoldAccrued &&
                Squad.HoldTicks == other.Squad.HoldTicks && Policy == other.Policy &&
                Guarding == other.Guarding && Shield == other.Shield && Gate == other.Gate &&
                Controlled == other.Controlled && InspectCommands == other.InspectCommands && Fish == other.Fish;
        }

        private SelectionFacts ObserveRepresentative()
        {
            Entity entity = representative;
            if (entity == Entity.Null || !EntityManager.Exists(entity)) return default;
            var facts = new SelectionFacts
                { Entity = entity, Controlled = Controls(entity), InspectCommands = CanInspectCommands(entity) };
            if (EntityManager.HasComponent<C3ProductionReplicaState>(entity))
            {
                facts.HasProduction = true;
                facts.Production = EntityManager.GetComponentData<C3ProductionReplicaState>(entity);
            }
            if (EntityManager.HasComponent<C3SquadRuntime>(entity))
                facts.Squad = EntityManager.GetComponentData<C3SquadRuntime>(entity);
            if (EntityManager.HasComponent<C3CombatPolicy>(entity))
                facts.Policy = EntityManager.GetComponentData<C3CombatPolicy>(entity).Flags;
            if (EntityManager.HasComponent<C3ReplicaCombat>(entity))
                facts.Guarding = EntityManager.GetComponentData<C3ReplicaCombat>(entity).Guarding;
            if (EntityManager.HasComponent<C3Health>(entity))
                facts.Shield = EntityManager.GetComponentData<C3Health>(entity).CurrentShield;
            if (EntityManager.HasComponent<C3Gate>(entity))
                facts.Gate = EntityManager.GetComponentData<C3Gate>(entity).Open ? (byte)2 : (byte)1;
            if (!string.IsNullOrEmpty(appliedState?.Fish)) facts.Fish = SelectedFish(selected, out _);
            return facts;
        }

        internal UnitControlState BuildState(
            IReadOnlyList<Entity> selected,
            IReadOnlyList<string> resources,
            out bool homogeneous,
            bool requireSelected)
        {
            homogeneous = false;
            productionMeters.Clear();
            holdMeter = (-1, default);
            representative = Entity.Null;
            if (selected.Count == 0)
            {
                return UnitControlState.Empty(resources);
            }

            bool censusReady = reuseCensus && !censusInvalid.Value;
            reuseCensus = false;
            if (!censusReady && !RunCensus(selected, requireSelected))
            {
                return UnitControlState.Empty(resources);
            }

            representative = censusGroups.Length > 0 ? censusGroups[0].First : selected[0];
            if (Process.Settings.Effective.InspectionMode == C3InspectionMode.Legacy &&
                !LocalPlayer.Controls.IsEmpty && !Controls(representative))
                return UnitControlState.Empty(resources);
            if (censusGroups.Length == 1) representative = FreeBuilding(selected, representative);
            if (InspectionOwner != countedInspectionOwner) HudStatus();
            var types = rosterTypes;
            types.Clear();
            foreach (CensusGroup group in censusGroups)
            {
                C3Selectable selectable = EntityManager.GetComponentData<C3Selectable>(group.First);
                (string name, string icon, _) = DefinitionTexts(group.First);
                types.Add((group.Key.Squad,
                    group.Key.Squad != 0 ? "squad:" + group.Key.Squad : group.Key.Owner + "/" + selectable.CountryId + "/" + selectable.TypeId,
                    new TypeProjection(name, icon, group.Count,
                        group.Key.Squad == 0 ? "" : CountText(group.RosterIndex + 1), MineResourceIcon(group.First)),
                    EntityManager.HasComponent<WorldEntityOwner>(group.First)
                        ? EntityManager.GetComponentData<WorldEntityOwner>(group.First).SlotId : default,
                    group.Key.Squad != 0 ? (0, group.RosterIndex) : RosterOrder(group.First)));
            }
            homogeneous = types.Count == 1 && censusSummary.Value.AllSameOwner;
            C3Selectable firstSelectable = EntityManager.GetComponentData<C3Selectable>(representative);

            if (homogeneous)
            {
                C3Health representativeDurability =
                    EntityManager.GetComponentData<C3Health>(representative);
                int currentHitPoints = Mathf.Max(
                    representativeDurability.CurrentHitPoints,
                    0);
                int maximumHitPoints = MaximumHitPoints(representative);
                float healthRatio = maximumHitPoints > 0
                    ? currentHitPoints / (float)maximumHitPoints
                    : 0f;
                C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
                C3NationUnitIndex definitionIndex = EntityManager
                    .GetComponentData<C3NationUnitIndex>(representative);
                int definitionOffset = definitionIndex.BlobArrayIndex - 1;
                if (!definitionIndex.IsResolved || definitionOffset < 0 ||
                    definitionOffset >= catalogs.NationUnits.Count)
                {
                    return UnitControlState.Empty(resources);
                }

                C3NationUnit definition = catalogs.NationUnits.DefinitionAt(definitionOffset);
                bool constructing = EntityManager.HasComponent<C3ConstructionSite>(representative) &&
                    EntityManager.GetComponentData<C3ConstructionSite>(representative).Status == C3ConstructionStatus.Unfinished;
                bool detailed = CanInspectCommands(representative);
                // C3Health's shield already includes the squad's current bonus.
                C3SquadRuntime squad = EntityManager.HasComponent<C3SquadRuntime>(representative)
                    ? EntityManager.GetComponentData<C3SquadRuntime>(representative) : default;
                C3DefinitionResearch research = OwnerResearch(representative, definition.Id);
                var texts = DefinitionTexts(representative);
                string name = detailed ? texts.Name :
                    (localization?.UnitName(definition.Id.ObjectSid.ToString()) ?? definition.Id.ObjectSid.ToString()) + " (" +
                    (localization?.UnitName(definition.Id.NationSid.ToString()) ?? definition.Id.NationSid.ToString()) + ")";
                return new UnitControlState(
                    resources,
                    name,
                    texts.Icon,
                    types[0].Projection.Count,
                    currentHitPoints,
                    healthRatio,
                    BuildCommands(representative, selected),
                    primaryStats: constructing || !detailed ? null : PrimaryStats(definition,
                        representativeDurability.CurrentShield - squad.ShieldBonus, squad.ShieldBonus, squad.DamageBonus,
                        research, catalogs.Rules.Interface, chunkCensus ? selectionKills : selected.Sum(entity =>
                            EntityManager.HasComponent<C3UnitKillCount>(entity)
                                ? EntityManager.GetComponentData<C3UnitKillCount>(entity).Value : 0)),
                    protectionStats: constructing || !detailed ? null : ProtectionStats(definition, research, catalogs.Rules.Interface),
                    selectionVersion: SelectionVersion(),
                    showReload: detailed && !constructing && ShowsReload(definition.Definition.Combat),
                    inside: detailed ? InsideText(representative, definition, catalogs) : string.Empty,
                    artilleryLimits: detailed ? ArtilleryLimits(definition, OwnerEconomy(representative)?.Player, catalogs.Rules.Interface) : string.Empty,
                    showMarket: marketShown,
                    fish: detailed && definition.Definition.Fishing is C3FishingDefinition fishing
                        ? FishText(selected, fishing, research) : string.Empty);
            }

            const int columns = C3UI.Controls.UnitControl.C3UnitControl.MaximumRosterColumns;
            UnitControlCommandState[] roster = new UnitControlCommandState[3 * columns];
            Array.Fill(roster, UnitControlCommandState.Empty);
            int index = 0;
            bool showOwners = LocalPlayer.IsSpectator || types.Any(type => !LocalPlayer.Controls.Contains(type.Owner));
            // Squads first by their number, then loose types by country and by
            // place in the country's roster.
            for (int pass = 0; pass < 2; pass++)
            foreach (var pair in types.OrderBy(type => type.Order))
            {
                if ((pair.Squad != 0) != (pass == 0)) continue;
                if (index == 2 * columns)
                {
                    break;
                }

                TypeProjection projection = pair.Projection;
                string key = pair.Key;
                string count = CountText(projection.Count);
                roster[index++] = new UnitControlCommandState(Process.Hotkeys,
                    "selection-type:" + key,
                    projection.Name,
                    projection.Icon,
                    Text.Key("ui.selection.count", "%count% selected").Replace("%count%", count),
                    enabled: true,
                    count: count, badge: projection.Badge, owner: showOwners ? pair.Owner : default,
                    command: new(UnitControlCommandKind.SelectionType, key), resourceIcon: projection.ResourceIcon);
            }

            if (CanInspectCommands(representative)) AddCombatCommands(roster, columns, roster: true);
            bool readOnly = !Controls(representative);
            return new UnitControlState(
                resources,
                string.Empty,
                string.Empty,
                0,
                0,
                0f,
                InspectCommands(roster, readOnly),
                showSelectedUnitInfo: false,
                selectionVersion: SelectionVersion());
        }

        private int SelectedFish(IReadOnlyList<Entity> entities, out int boats)
        {
            int fish = 0;
            boats = 0;
            foreach (Entity entity in entities)
            {
                if (!EntityManager.Exists(entity) || !EntityManager.HasComponent<C3ReplicaCombat>(entity)) continue;
                fish += EntityManager.GetComponentData<C3ReplicaCombat>(entity).Fish;
                boats++;
            }
            return fish;
        }

        // As in the Renaissance mod, the selected boats' catch against their
        // researched capacity, in thousands from 100000.
        private string FishText(IReadOnlyList<Entity> selected, C3FishingDefinition fishing, in C3DefinitionResearch research)
        {
            int fish = SelectedFish(selected, out int boats);
            int capacity = boats * (int)math.round(fishing.Load * research.FishingFactor);
            string Format(int value) => capacity < 100000 ? value.ToString() : value / 1000 + "k";
            return Text.Key("ui.selection.fish", "Fish: %amount%/%maxamount%")
                .Replace("%amount%", Format(fish)).Replace("%maxamount%", Format(capacity));
        }

        internal C3DefinitionResearch OwnerResearch(Entity entity, C3NationUnitId id) =>
            OwnerEconomy(entity)?.Player.DefinitionResearch(id) ?? C3DefinitionResearch.None;

        // The column-major flow puts weapon 0 above the shield and weapon 1
        // beside it. Only the first two enabled slots with damage count. The
        // original shows the researched damage as one number; only a squad's
        // current bonus is appended.
        internal static IReadOnlyList<UnitControlStatState> PrimaryStats(
            C3NationUnit definition, int shield, int shieldBonus, int damageBonus,
            in C3DefinitionResearch research, C3InterfaceLooks looks, int kills = 0)
        {
            var weapons = new List<UnitControlStatState>(2);
            foreach (C3WeaponMountDefinition weapon in definition.Definition.Combat.Weapons)
            {
                int researched = research.Weapon(weapon.SourceSlot).Damage(weapon.Damage);
                if (researched == 0) continue;
                string damage = researched.ToString();
                if (damageBonus != 0 && weapon.Kind != C3WeaponKind.FireArrow) damage += "+" + damageBonus;
                if (!looks.Damage.TryGetValue(weapon.Kind, out (string Icon, string Hint) look)) continue;
                weapons.Add(new UnitControlStatState(look.Icon, damage, hint: look.Hint));
                if (weapons.Count == 2) break;
            }

            bool ship = definition.Definition.Medium == C3ObjectMedium.Water;
            var stats = new List<UnitControlStatState>(3);
            if (weapons.Count > 0) stats.Add(weapons[0]);
            else if (!ship && !definition.Definition.Building) stats.Add(UnitControlStatState.Hidden);
            stats.Add(new UnitControlStatState("hud-material://icons.defence.0",
                shield != 0 || shieldBonus > 0
                    ? shieldBonus != 0 ? shield + "+" + shieldBonus : shield.ToString()
                    : string.Empty,
                zero: shield == 0 && shieldBonus == 0, hint: "unitpanel.hint.shield"));
            if (weapons.Count > 1) stats.Add(weapons[1]);
            if (kills > 0)
            {
                int cell = stats.Count == 1 ? 2 : 3;
                while (stats.Count < cell) stats.Add(UnitControlStatState.Hidden);
                stats.Add(new UnitControlStatState("hud-material://icons.kills", kills.ToString(), hint: "unitpanel.info.kills"));
            }
            return stats;
        }

        // The original shows the reload meter for objects with bshowdelay:
        // musketeers, archers, grenadiers, dragoons, tatars, artillery, ships,
        // ports and towers. The export drops that flag; in stock data it is
        // exactly the types with a ranged weapon.
        internal static bool ShowsReload(C3GameplayCombatDefinition combat)
        {
            foreach (C3WeaponMountDefinition weapon in combat.Weapons)
                if (weapon.Kind is not (C3WeaponKind.None or C3WeaponKind.Pike or C3WeaponKind.Sword or C3WeaponKind.Heal))
                    return true;
            return false;
        }

        // The shown unit's reloaded fraction: time since its last release over
        // the release-to-ready window, full when it has not fired. Read from
        // the replicated combat state at the presented tick; a style value, no
        // allocation.
        private void UpdateReload()
        {
            if (appliedState == null || !appliedState.ShowReload || representative == Entity.Null ||
                !EntityManager.Exists(representative)) return;
            float fraction = 1;
            if (EntityManager.HasComponent<C3UnitAttackCooldown>(representative) &&
                SystemAPI.TryGetSingleton(out C3ReplicaClock clock))
                fraction = ReloadFraction(EntityManager.GetComponentData<C3UnitAttackCooldown>(representative), clock.ViewTick);
            UnitControl.ApplyReload(fraction);
        }

        // The hold's progress bar follows its curve at the presented tick:
        // the runtime changes only on the hold's own events.
        private void UpdateHoldProgress()
        {
            if (appliedState == null || holdMeter.Command < 0) return;
            UnitControl.ApplyCommandProgress(holdMeter.Command, holdMeter.Squad.HoldProgress(ViewTick()) / 255f);
        }

        private ulong ViewTick() => SystemAPI.TryGetSingleton(out C3ReplicaClock clock) && clock.ViewTick > 0
            ? (ulong)clock.ViewTick
            : 0;

        private void UpdateProductionProgress()
        {
            if (appliedState == null || productionMeters.Count == 0)
                return;
            foreach (var meter in productionMeters)
            {
                float progress = 0f;
                foreach (Entity entity in selected)
                    if (EntityManager.Exists(entity))
                        progress = Mathf.Max(progress, Queued(entity, meter.Product).ProgressRatio);
                UnitControl.ApplyCommandProgress(meter.Command, progress);
            }
        }

        internal static float ReloadFraction(in C3UnitAttackCooldown cooldown, double viewTick)
        {
            // The one-tick spacing inside a volley is not a reload.
            if (cooldown.LastReleaseTick == 0 || cooldown.ReadyTick <= cooldown.LastReleaseTick + 1) return 1;
            return Mathf.Clamp01((float)((viewTick - cooldown.LastReleaseTick) / (cooldown.ReadyTick - cooldown.LastReleaseTick)));
        }

        // Six fixed cells in two rows, the researched protection. Buildings
        // show only positive protection, and no stock building has any. A
        // transport lists what is inside in their place (bshowinside).
        internal static IReadOnlyList<UnitControlStatState> ProtectionStats(C3NationUnit definition,
            in C3DefinitionResearch research, C3InterfaceLooks looks)
        {
            if (definition.Definition.Building || definition.Definition.Transport != null) return Array.Empty<UnitControlStatState>();
            var stats = new UnitControlStatState[looks.Protection.Count];
            for (int index = 0; index < stats.Length; index++)
            {
                (C3WeaponKind kind, string icon, string hint) = looks.Protection[index];
                int value = definition.Definition.Combat.Protection[(int)kind] + research.AddedProtection(kind);
                stats[index] = new UnitControlStatState(icon,
                    value > 0 ? value.ToString() : string.Empty, zero: value <= 0, hint: hint);
            }

            return stats;
        }
        private int SelectionVersion() => selectionView.IsEmpty ? 0 : selectionView.GetSingleton<C3SelectionView>().Version;

        private bool TryGetLocalResourceState(
            out C3LocalPlayerResourceState result)
        {
            int count = resourceStates.CalculateEntityCount();
            if (count == 0)
            {
                result = default;
                return false;
            }

            if (count != 1)
            {
                throw new InvalidOperationException(
                    "The local player resource state is duplicated.");
            }

            result = resourceStates.GetSingleton<C3LocalPlayerResourceState>();
            if (Predictions is C3CommandPredictionSystem predictions)
            {
                // What unsettled commands spend or refund shows as done already.
                C3PlayerResourceLedger available = predictions.Available(result);
                result.Food = Math.Max(0, available.Food);
                result.Wood = Math.Max(0, available.Wood);
                result.Stone = Math.Max(0, available.Stone);
                result.Gold = Math.Max(0, available.Gold);
                result.Iron = Math.Max(0, available.Iron);
                result.Coal = Math.Max(0, available.Coal);
            }

            return LocalPlayer.PrimarySlot.IsValid && result.PlayerSlot == LocalPlayer.PrimarySlot.Value;
        }

        private C3CommandPredictionSystem? Predictions =>
            World.GetExistingSystemManaged<C3CommandPredictionSystem>();

        // SequenceEqual without its enumerators: this runs every frame.
        private static bool SameItems<T>(IReadOnlyList<T> left, IReadOnlyList<T> right) where T : IEquatable<T>
        {
            if (ReferenceEquals(left, right)) return true;
            if (left.Count != right.Count) return false;
            for (int index = 0; index < left.Count; index++)
                if (!EqualityComparer<T>.Default.Equals(left[index], right[index])) return false;
            return true;
        }

        private IReadOnlyList<string> ResourceStrings(C3LocalPlayerResourceState state)
        {
            var amounts = (state.Wood, state.Food, state.Stone, state.Gold, state.Iron, state.Coal);
            if (formattedResources != null && amounts == formattedResourceAmounts)
                return formattedResources;

            formattedResourceAmounts = amounts;
            return formattedResources = new[]
            {
                state.Wood.ToString(),
                state.Food.ToString(),
                state.Stone.ToString(),
                state.Gold.ToString(),
                state.Iron.ToString(),
                state.Coal.ToString()
            };
        }

        private int MaximumHitPoints(Entity entity)
        {
            int replicated = EntityManager.GetComponentData<C3Health>(entity).MaximumHitPoints;
            if (replicated > 0) return replicated;
            C3NationUnitIndex definitionIndex =
                EntityManager.GetComponentData<C3NationUnitIndex>(entity);
            if (definitionIndex.IsResolved &&
                !definitionCatalog.IsEmptyIgnoreFilter)
            {
                C3NationUnitCatalogReference catalog =
                    definitionCatalog.GetSingleton<
                        C3NationUnitCatalogReference>();
                if (catalog.Blob.IsCreated &&
                    definitionIndex.BlobArrayIndex <
                    catalog.Blob.Value.NationUnits.Length)
                {
                    return Mathf.Max(
                        catalog.Blob.Value.DefinitionAt(
                            definitionIndex.BlobArrayIndex).MaxHitPoints,
                        0);
                }
            }

            return Mathf.Max(
                EntityManager.GetComponentData<C3Health>(entity)
                    .CurrentHitPoints,
                0);
        }

        // The country's place among the countries and the unit's member slot
        // in it (its Priority), the original's gSelection[cid][id] order.
        private (int Country, int Member) RosterOrder(Entity entity)
        {
            C3NationUnit unit = C3WorldCatalogAccess.CountryUnitOf(EntityManager, entity);
            IReadOnlyList<C3NationUnits> countries = C3WorldCatalogAccess.Get(EntityManager).Nations.All;
            int country = 0;
            while (country < countries.Count &&
                   !countries[country].Sid.Equals(unit.Id.NationSid.ToString(), StringComparison.OrdinalIgnoreCase))
                country++;
            return (country, unit.Priority);
        }

        // Name, icon and type SID of an entity's gameplay definition, built
        // once per definition.
        private (string Name, string Icon, string TypeSid) DefinitionTexts(Entity entity)
        {
            int definition = EntityManager.GetComponentData<C3NationUnitIndex>(entity).BlobArrayIndex;
            if (definitionTexts.TryGetValue(definition, out var texts)) return texts;
            C3Selectable selectable = EntityManager.GetComponentData<C3Selectable>(entity);
            EnsureLocalization();
            string type = selectable.TypeId.ToString();
            // The original names every mine just Mine; its resource tells them
            // apart, as in the object palette.
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
            string qualifier = definition > 0 && definition <= catalogs.NationUnits.Count &&
                MineResource(catalogs.NationUnits.DefinitionAt(definition - 1), catalogs) is C3ResourceKind resource
                ? " (" + UnitControlTooltips.ResourceLabel(Text, resource) + ")" : "";
            texts = (localization?.DisplayName(Text, selectable.CountryId.ToString(), type, qualifier) ??
                    EntityManager.GetComponentData<C3MapObject>(entity).BaseName.ToString(),
                Icon(selectable), type);
            definitionTexts.Add(definition, texts);
            return texts;
        }

        // The resource bar's icon for a mine's resource, else empty; none
        // under the Helpers rule Off, as the original's panel has none.
        private string MineResourceIcon(Entity entity)
        {
            if (Process.Settings.HelpersOff) return string.Empty;
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
            int definition = EntityManager.GetComponentData<C3NationUnitIndex>(entity).BlobArrayIndex;
            return definition > 0 && definition <= catalogs.NationUnits.Count &&
                MineResource(catalogs.NationUnits.DefinitionAt(definition - 1), catalogs) is C3ResourceKind resource
                ? catalogs.Rules.Interface.Resource(resource).Marker
                : string.Empty;
        }

        // A building selection shows the first built building that is not
        // researching, else the first built one.
        private Entity FreeBuilding(IReadOnlyList<Entity> selection, Entity fallback)
        {
            if (!EntityManager.HasComponent<C3Building>(fallback)) return fallback;
            C3LocalEconomyState? economy = OwnerEconomy(fallback);
            Entity built = Entity.Null;
            foreach (Entity entity in selection)
            {
                if (!EntityManager.HasComponent<C3Building>(entity) || !Built(entity)) continue;
                if (!ResearchBusy(entity, economy)) return entity;
                if (built == Entity.Null) built = entity;
            }
            return built != Entity.Null ? built : fallback;
        }

        // A start goes to the first selected building that is built, not
        // researching and, for a host research, at its level; a cancel goes to
        // the one running it. A player research runs on one host at a time.
        // The selected building the panel shows, which its commands address.
        public bool TryPanelBuilding(out WorldEntityId building)
        {
            building = default;
            if (representative == Entity.Null || !EntityManager.Exists(representative) || !Controls(representative) ||
                !EntityManager.HasComponent<C3Building>(representative) ||
                !EntityManager.HasComponent<C3Selected>(representative) ||
                !EntityManager.IsComponentEnabled<C3Selected>(representative))
                return false;
            building = EntityManager.GetComponentData<WorldEntityIdentity>(representative).Id;
            return building.IsValid;
        }

        public bool TryResearchHost(C3ResearchId research, bool cancel, out WorldEntityId host)
        {
            bool found = TryResearchHosts(research, cancel, out WorldEntityId[] hosts);
            host = found ? hosts[0] : default;
            return found;
        }

        // An individual upgrade starts on every eligible selected host; the
        // original starts one per click.
        public bool TryResearchHosts(C3ResearchId research, bool cancel, out WorldEntityId[] hosts) =>
            TryResearchHosts(research, cancel, selected, out hosts);

        // candidates: the hosts a click acts on, in the order it tries them:
        // the selection for a cell, everything owned for a plan item
        // (C3SelectionUiSystem.Plans).
        private bool TryResearchHosts(C3ResearchId research, bool cancel, IReadOnlyList<Entity> candidates,
            out WorldEntityId[] hosts)
        {
            hosts = Array.Empty<WorldEntityId>();
            var found = new List<WorldEntityId>();
            C3LocalEconomyState? economy = LocalEconomy();
            if (economy == null ||
                !C3WorldCatalogAccess.Get(EntityManager).Research.TryGet(research, out C3Research? definition))
                return false;
            if (!cancel && definition.Effect is C3ResearchEffect.BuildGate && candidates.Count != 1) return false;
            ulong runningHost = economy.Player.Research(definition).HostId;
            if (!cancel && definition.Scope != C3ResearchScope.Host && runningHost != 0 &&
                !(Predictions != null && Predictions.TryPredictedResearch(runningHost, out var predicted) && !predicted.IsValid))
                return false;
            C3ResearchCatalog catalog = C3WorldCatalogAccess.Get(EntityManager).Research;
            foreach (Entity entity in candidates)
            {
                if (!EntityManager.Exists(entity) || !Controls(entity) || !ResearchHost(entity) || !Alive(entity) ||
                    !Hosts(catalog, entity, research)) continue;
                WorldEntityId id = EntityManager.GetComponentData<WorldEntityIdentity>(entity).Id;
                economy.Hosts.TryGetValue(id.Value, out C3ResearchHostState state);
                bool eligible = cancel
                    ? RunningResearch(id.Value, state).Equals(research)
                    : Built(entity) && !ResearchBusy(entity, economy) &&
                      (definition.Scope != C3ResearchScope.Host || definition.Level == state.IndividualLevel + 2);
                if (!eligible) continue;
                found.Add(id);
                if (cancel || definition.Scope != C3ResearchScope.Host) break;
            }
            hosts = found.ToArray();
            return hosts.Length > 0;
        }

        // A unit hosts its own individual upgrades (ferry.1).
        private bool ResearchHost(Entity entity) =>
            EntityManager.HasComponent<C3Building>(entity) || EntityManager.HasComponent<C3Unit>(entity);

        // Only a host whose menu lists the research can run it (the
        // authority's check in C3ResearchSystem.Apply).
        private bool Hosts(C3ResearchCatalog catalog, Entity entity, C3ResearchId research)
        {
            if (!EntityManager.HasComponent<C3NationUnitIndex>(entity)) return false;
            foreach (C3ResearchId id in catalog.Menu(C3WorldCatalogAccess.IdOf(EntityManager, entity)))
                if (id.Equals(research)) return true;
            return false;
        }

        private bool Built(Entity building) => !EntityManager.HasComponent<C3ConstructionSite>(building) ||
            EntityManager.GetComponentData<C3ConstructionSite>(building).Status != C3ConstructionStatus.Unfinished;

        private bool ResearchBusy(Entity building, C3LocalEconomyState? economy)
        {
            ulong id = EntityManager.GetComponentData<WorldEntityIdentity>(building).Id.Value;
            C3ResearchHostState state = default;
            economy?.Hosts.TryGetValue(id, out state);
            return (Controls(building) ? RunningResearch(id, state) : Running(state)).IsValid;
        }

        // A start or cancel the server has not settled yet counts as done.
        private C3ResearchId RunningResearch(ulong host, C3ResearchHostState state) =>
            Predictions != null && Predictions.TryPredictedResearch(host, out C3ResearchId predicted)
                ? predicted : Running(state);

        private C3ResearchId Running(C3ResearchHostState state) =>
            C3WorldCatalogAccess.Get(EntityManager).Match.ResearchOrNone(state.Research);

        private string CountText(int count)
        {
            while (countTexts.Count <= count) countTexts.Add(countTexts.Count.ToString());
            return countTexts[count];
        }

        private static float BuildTimeFactor(C3PlayerEconomyState? economy, C3NationUnitId id) =>
            economy?.DefinitionResearch(id).BuildTimeFactor ?? 1;

        private C3LocalEconomyState? LocalEconomy() => C3ClientReplicationReceiveSystem.LocalEconomyOf(EntityManager);

        internal IReadOnlyList<UnitControlCommandState> BuildCommands(
            Entity builder, IReadOnlyList<Entity> selection)
        {
            if (!CanInspectCommands(builder))
                return UnitControlState.EmptyCommands();
            bool readOnly = !Controls(builder);

            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
            C3NationUnitIndex definitionIndex = EntityManager
                .GetComponentData<C3NationUnitIndex>(builder);
            int catalogOffset = definitionIndex.BlobArrayIndex - 1;
            if (!definitionIndex.IsResolved || catalogOffset < 0 ||
                catalogOffset >= catalogs.NationUnits.Count)
            {
                return UnitControlState.EmptyCommands();
            }

            C3NationUnitId builderId = catalogs.NationUnits
                .DefinitionAt(catalogOffset).Id;
            if (EntityManager.HasComponent<C3ConstructionSite>(builder) &&
                EntityManager.GetComponentData<C3ConstructionSite>(builder).Status == C3ConstructionStatus.Unfinished)
            {
                return UnitControlState.EmptyCommands();
            }
            // A market shows only the market panel.
            if (catalogs.NationUnits.DefinitionAt(catalogOffset).AiRole == catalogs.Rules.MarketAiRole)
                return InspectCommands(MarketCommands(readOnly), readOnly);
            C3ConstructionCatalog construction = catalogs.Construction;
            EnsureLocalization();
            C3LocalEconomyState? replica = OwnerEconomy(builder);
            C3PlayerEconomyState? economy = replica?.Player;
            C3PlayerResourceLedger tooltipResources = replica?.Resources ?? default;
            if (!readOnly && EntityManager.GetComponentData<WorldEntityOwner>(builder).SlotId == LocalPlayer.PrimarySlot &&
                TryGetLocalResourceState(out var resourceState))
                tooltipResources = new C3PlayerResourceLedger
                {
                    Food = resourceState.Food, Wood = resourceState.Wood, Stone = resourceState.Stone,
                    Gold = resourceState.Gold, Iron = resourceState.Iron, Coal = resourceState.Coal
                };
            C3ResearchHostState host = default;
            ulong hostId = EntityManager.GetComponentData<WorldEntityIdentity>(builder).Id.Value;
            if (replica != null) replica.Hosts.TryGetValue(hostId, out host);
            if (!readOnly && Predictions != null) host = Predictions.ResearchHost(hostId, host);
            // The panel shows the research of every selected host, not only
            // the representative's.
            activeResearch.Clear();
            var selectedHosts = new List<(Entity Entity, C3ResearchHostState State)> { (builder, host) };
            if (ResearchHost(builder))
            {
                foreach (Entity entity in selection)
                {
                    if (!ResearchHost(entity)) continue;
                    ulong id = EntityManager.GetComponentData<WorldEntityIdentity>(entity).Id.Value;
                    C3ResearchHostState state = default;
                    replica?.Hosts.TryGetValue(id, out state);
                    if (!readOnly && Predictions != null) state = Predictions.ResearchHost(id, state);
                    C3ResearchId running = readOnly ? Running(state) : RunningResearch(id, state);
                    if (running.IsValid) activeResearch.TryAdd(running, state);
                    if (entity != builder) selectedHosts.Add((entity, state));
                }
            }
            // A host's own level is judged on a selected host it is the next
            // level of, a free one first, so a selection of hosts at several
            // levels offers each of their next levels.
            C3ResearchHostState LevelHost(C3ResearchId id, C3Research research)
            {
                if (research.Scope != C3ResearchScope.Host) return host;
                C3ResearchHostState? busy = null;
                foreach ((Entity entity, C3ResearchHostState state) in selectedHosts)
                {
                    if (research.Level != state.IndividualLevel + 2 || !Hosts(catalogs.Research, entity, id)) continue;
                    if (!state.IsWorking) return state;
                    busy ??= state;
                }
                return busy ?? host;
            }
            var researchMenu = catalogs.Research.Menu(builderId);
            int columns = C3UnitControlGrid.Columns(catalogs.Research, builderId,
                Screen.width >= 1152 && formationProfile != null ? Math.Max(8, 7 + formationProfile.UnitSids.Count) : 8);
            int mineOccupants = EntityManager.HasComponent<C3MineAvailability>(builder) ? SumMineTypes(selection) : 0;
            if (mineOccupants > 0) columns = Math.Max(columns, mineTypes.Count);
            UnitControlCommandState[] commands = new UnitControlCommandState[columns * 3];
            Array.Fill(commands, UnitControlCommandState.Empty);
            // Entries waiting for a research take their cell last, and only
            // when nothing available holds it.
            List<(int Cell, UnitControlCommandState State)> waiting = new();
            const float unavailableMaskOpacity = C3UI.Controls.UnitControl.C3CommandSlot.UnavailableMaskOpacity;
            int Cell(int vanillaSlot) => C3UnitControlGrid.ProductionCell(vanillaSlot, columns);
            bool port = catalogs.NationUnits.DefinitionAt(catalogOffset).Definition.Usage == C3ObjectUsage.Port;
            int ReserveCell(int preferred, bool priority = false)
            {
                int free = C3UnitControlGrid.FreeCell(preferred, columns, commands.Length, cell => commands[cell].Visible);
                if (free == preferred) return preferred;
                if (free < 0)
                {
                    if (overflowingMenus.Add(builderId))
                        Debug.LogWarning($"The unit menu for '{builderId}' is full; skipping content that does not fit.");
                    return -1;
                }
                if (!priority) return free;
                commands[free] = commands[preferred];
                commands[preferred] = UnitControlCommandState.Empty;
                for (int index = 0; index < productionMeters.Count; index++)
                    if (productionMeters[index].Item1 == preferred)
                        productionMeters[index] = (free, productionMeters[index].Item2);
                return preferred;
            }
            bool CanAfford(IReadOnlyList<C3ResourceCost> costs) => tooltipResources.CanAfford(costs);
            bool showConstruction = construction.TryGetMenu(
                    builderId,
                    out IReadOnlyList<C3ConstructionMenuSlot>? menu);
            if (showConstruction)
            {
                foreach (C3ConstructionMenuSlot slot in menu)
                {
                    C3ConstructionDefinition definition = slot.Definition;
                    string objectSid = definition.Id.ObjectSid.ToString();
                    var reason = economy == null ? C3EconomyBlockReason.Disabled : C3EconomyRules.ObjectAccess(
                        economy, catalogs, definition.Id, definition.UnitLockId, definition.UnitLockCount);
                    IReadOnlyList<C3Research>? unlockers = null;
                    if (reason == C3EconomyBlockReason.Disabled && (economy == null ||
                            (unlockers = C3EconomyRules.ObjectUnlockers(economy, catalogs, definition.Id)) == null)) continue;
                    bool limited = reason is C3EconomyBlockReason.QuantityLimit or C3EconomyBlockReason.ArtilleryLimit;
                    var costs = economy == null ? definition.Costs : C3EconomyRules.CurrentPrice(economy, catalogs, definition.Id);
                    bool affordable = CanAfford(costs);
                    string title = localization?.UnitName(objectSid) ?? objectSid;
                    catalogs.NationUnits.TryGet(definition.Id, out var productDefinition);
                    string description = localization?.TooltipDescription(objectSid, productDefinition!.Definition.FarmCapacity) ?? string.Empty;
                    IReadOnlyList<C3TooltipRequirement> requirements = UnitControlTooltips.Requirements(Text, catalogs.Economy.Get(definition.Id).Prerequisites, economy, catalogs.Research, localization, unlockers);
                    var buildCommand = new UnitControlCommandState(Process.Hotkeys,
                        definition.CommandId,
                        title,
                        IconCatalog.ResolveObjectIcon(objectSid, isBuilding: true),
                        description,
                        enabled: reason == C3EconomyBlockReason.None && affordable,
                        iconOpacity: affordable || reason != C3EconomyBlockReason.None ? 1f : 0.4f,
                        limitReached: limited,
                        maskOpacity: limited || reason == C3EconomyBlockReason.None
                            ? 0f
                            : unavailableMaskOpacity,
                        tooltip: UnitControlTooltips.Production(Text, new C3TooltipName(title), costs, tooltipResources,
                            UnitControlTooltips.BuildingTime(definition.DurationSeconds * BuildTimeFactor(economy, definition.Id), catalogs.Rules),
                            description, requirements, RootError(reason) ?? LimitError(reason, economy, definition.Id, definition.UnitLockId, definition.UnitLockCount, productDefinition!.Definition.ArtilleryIndex)),
                        command: new(UnitControlCommandKind.Build, definition.Id.ToString()), buildingHotkeys: IconCatalog.Hotkeys);
                    if (unlockers != null) waiting.Add((Cell(slot.Slot), buildCommand));
                    else commands[Cell(slot.Slot)] = buildCommand;
                }
            }

            if (EntityManager.HasComponent<C3Building>(builder) &&
                catalogs.Production.TryGetMenu(
                    builderId,
                    out IReadOnlyList<C3ProductionOption>? production))
            {
                foreach (C3ProductionOption option in production)
                {
                    if (option.HudSlot < 0 || option.HudSlot >= commands.Length ||
                        commands[Cell(option.HudSlot)].Visible)
                    {
                        continue;
                    }
                    string objectSid = option.Product.ObjectSid.ToString();
                    // The original counts every queued order of the product
                    // on its cell, and shows progress for the one being made.
                    long queued = 0;
                    int infiniteProducers = 0;
                    float progress = 0f;
                    bool producing = false;
                    foreach (Entity entity in selected)
                    {
                        C3QueuedProduct queuedProduct = Queued(entity, option.Product);
                        int count = queuedProduct.Count;
                        bool repeat = queuedProduct.Repeat;
                        queued += count;
                        if (repeat) infiniteProducers++;
                        producing |= queuedProduct.IsActive;
                        progress = Mathf.Max(progress, queuedProduct.ProgressRatio);
                    }
                    var reason = economy == null ? C3EconomyBlockReason.Disabled : C3EconomyRules.ObjectAccess(
                        economy, catalogs, option.Product, option.UnitLockId, option.UnitLockCount);
                    IReadOnlyList<C3Research>? unlockers = null;
                    if (reason == C3EconomyBlockReason.Disabled && (economy == null ||
                            (unlockers = C3EconomyRules.ObjectUnlockers(economy, catalogs, option.Product)) == null)) continue;
                    bool limited = reason is C3EconomyBlockReason.QuantityLimit or C3EconomyBlockReason.ArtilleryLimit;
                    var costs = economy == null ? option.Costs : C3EconomyRules.CurrentPrice(economy, catalogs, option.Product);
                    producing &= !limited;
                    bool isField = option.Kind == C3ProductionKind.Field;
                    int productionCell = unlockers != null ? Cell(option.HudSlot) : ReserveCell(Cell(option.HudSlot));
                    if (productionCell < 0) continue;
                    if (producing && !isField) productionMeters.Add((productionCell, option.Product));
                    bool affordable = CanAfford(costs);
                    string title = localization?.UnitName(objectSid) ?? objectSid;
                    catalogs.NationUnits.TryGet(option.Product, out var productDefinition);
                    string description = localization?.TooltipDescription(objectSid, productDefinition!.Definition.FarmCapacity) ?? string.Empty;
                    IReadOnlyList<C3TooltipRequirement> requirements = UnitControlTooltips.Requirements(Text, catalogs.Economy.Get(option.Product).Prerequisites, economy, catalogs.Research, localization, unlockers);
                    var produceCommand = new UnitControlCommandState(Process.Hotkeys,
                        "produce:" + option.Product,
                        title,
                        "hud-material://icons.unit." + objectSid,
                        description,
                        // The original never disables a production cell for its price: a
                        // left click reports the shortfall, and a right click removes a
                        // queued order without any check.
                        enabled: reason == C3EconomyBlockReason.None || limited ||
                            queued > 0 || infiniteProducers > 0,
                        count: isField ? string.Empty : infiniteProducers > 0
                            ? infiniteProducers == 1 ? "∞" : "∞ " + infiniteProducers
                            : queued > 0 ? queued.ToString() : string.Empty,
                        progress: progress, showProgress: producing && !isField,
                        iconOpacity: affordable || reason != C3EconomyBlockReason.None ? 1f : 0.4f,
                        limitReached: limited,
                        maskOpacity: limited || reason == C3EconomyBlockReason.None
                            ? 0f
                            : unavailableMaskOpacity,
                        tooltip: UnitControlTooltips.Production(Text, new C3TooltipName(title), costs, tooltipResources,
                            UnitControlTooltips.UnitTime(option.DurationSeconds * BuildTimeFactor(economy, option.Product)),
                            description + (isField ? "\n" + Text.Key("ui.selection.sow_fields", "Sow fields around this mill.\nAdding several at once also pays this cost and still sows once.") : string.Empty),
                            requirements, RootError(reason) ?? LimitError(reason, economy, option.Product, option.UnitLockId, option.UnitLockCount, productDefinition!.Definition.ArtilleryIndex)),
                        hotkeyId: isField ? "unit:reseed" : string.Empty, command: new(UnitControlCommandKind.Produce, option.Product.ToString()));
                    if (unlockers != null) waiting.Add((productionCell, produceCommand));
                    else commands[productionCell] = produceCommand;
                }

            }

            if (catalogs.NationUnits.DefinitionAt(catalogOffset).Definition.Usage == C3ObjectUsage.Center)
            {
                commands[2] = IdleEconomyCommand("select:idlepeasants", UnitControlCommandKind.SelectIdlePeasants, "control.btn.idlepeasants",
                    "Idle peasants", "idlepeasants", InspectionIdleCounts().Workers);
                commands[3] = IdleEconomyCommand("select:idlemines", UnitControlCommandKind.SelectIdleMines, "control.btn.idlemines",
                    "Idle mines", "idlemines", InspectionIdleCounts().Mines);
            }

            var levels = new List<(C3Research Research, bool Waiting, UnitControlCommandState State)>();
            string upgradeHotkey = readOnly ? string.Empty : catalogs.NationUnits.DefinitionAt(catalogOffset).Definition.Usage switch
            {
                C3ObjectUsage.Mine => "unit:upgrademine",
                C3ObjectUsage.Mill => "unit:upgrademill",
                _ => string.Empty
            };
            startableResearch.Clear();
            foreach (var id in researchMenu)
            {
                if (!catalogs.Research.TryGet(id, out var research) || research.Row < 0 || research.Row >= 3) continue;
                C3ResearchHostState researchHost = LevelHost(id, research);
                bool active = activeResearch.TryGetValue(id, out C3ResearchHostState runningHost);
                // The original offers a gate only to a lone selected piece.
                if (!active && research.Effect is C3ResearchEffect.BuildGate && selection.Count != 1) continue;
                var reason = economy == null ? C3EconomyBlockReason.Disabled :
                    C3EconomyRules.ResearchAccess(economy, catalogs.Research, research, researchHost);
                if (!readOnly && reason == C3EconomyBlockReason.ResearchRunning && Predictions != null &&
                    Predictions.TryPredictedResearch(economy!.Research(research).HostId, out var predicted) && !predicted.IsValid)
                    reason = researchHost.IsWorking ? C3EconomyBlockReason.HostBusy :
                        C3EconomyRules.Prerequisites(economy, catalogs.Research, research.Prerequisites);
                IReadOnlyList<C3Research>? unlockers = !active && reason == C3EconomyBlockReason.Disabled && economy != null
                    ? C3EconomyRules.ResearchUnlockers(economy, catalogs.Research, research, researchHost, researchMenu) : null;
                if (!active && unlockers == null &&
                    reason is C3EconomyBlockReason.Disabled or C3EconomyBlockReason.ResearchCompleted or C3EconomyBlockReason.ResearchRunning) continue;
                // Fleet repair has a stable first cell; additions sharing an
                // authored cell flow into a free cell, including meters.
                bool fleetRepair = C3UnitControlGrid.KeepsCell(research, port);
                bool level = research.Scope == C3ResearchScope.Host && !fleetRepair;
                int cell = level ? 0 : unlockers != null ? C3UnitControlGrid.ResearchCell(research, columns, port)
                    : ReserveCell(C3UnitControlGrid.ResearchCell(research, columns, port), fleetRepair);
                if (cell < 0) continue;
                bool affordable = CanAfford(research.Costs);
                // A click charges each eligible selected host in turn.
                int payers = !active && research.Scope == C3ResearchScope.Host &&
                    TryResearchHosts(id, false, out WorldEntityId[] eligible) ? eligible.Length : 1;
                double tick = SystemAPI.TryGetSingleton<C3ReplicaClock>(out var clock) ? clock.EstimatedServerTick : 0;
                float progress = active && runningHost.FinishTick > runningHost.StartedTick
                    ? Mathf.Clamp01((float)((tick - runningHost.StartedTick) /
                        (runningHost.FinishTick - runningHost.StartedTick))) : 0;
                C3TooltipName researchTitle = localization?.ResearchTitle(research) ??
                    new C3TooltipName(id.ResearchSid.ToString());
                var researchCommand = new UnitControlCommandState(Process.Hotkeys,
                    "research:" + id,
                    researchTitle.ToString(),
                    IconCatalog.ResolveResearchIcon(id.ResearchSid.ToString()),
                    active ? Text.Key("ui.selection.cancel_research", "Right-click to cancel and refund research.") : string.Empty,
                    enabled: active || reason == C3EconomyBlockReason.None && affordable,
                    progress: progress, showProgress: active,
                    iconOpacity: active || affordable || reason != C3EconomyBlockReason.None ? 1f : 0.2f,
                    maskOpacity: active || reason == C3EconomyBlockReason.None
                        ? 0f
                        : reason == C3EconomyBlockReason.HostBusy
                            ? 0.65f
                            : unavailableMaskOpacity,
                    levelIcon: research.Level > 1 ? "hud-material://icons.num.small." + research.Level : string.Empty,
                    tooltip: UnitControlTooltips.Production(Text, researchTitle, research.Costs, tooltipResources, string.Empty,
                        localization?.TooltipDescription(id.ResearchSid.ToString()) ?? string.Empty,
                        UnitControlTooltips.Requirements(Text, research.Prerequisites, economy, catalogs.Research, localization, unlockers), RootError(active ? C3EconomyBlockReason.None : reason),
                        count: payers), command: new(UnitControlCommandKind.Research, id.ToString()));
                // A level another host already runs still starts on an idle
                // one; an unfinished host starts nothing.
                if (upgradeHotkey.Length > 0 && reason == C3EconomyBlockReason.None && affordable &&
                    TryResearchHosts(id, false, out _))
                    startableResearch.Add(researchCommand.Id!);
                if (level) levels.Add((research, unlockers != null, researchCommand));
                else if (unlockers != null) waiting.Add((cell, researchCommand));
                else commands[cell] = researchCommand;
            }

            // Every level of a host shares its authored cell: the levels a
            // selection offers line up from there, lowest first, with no gap
            // for a hidden waiting one.
            levels.Sort((a, b) => a.Research.Level.CompareTo(b.Research.Level));
            var levelsAt = new Dictionary<int, int>();
            foreach ((C3Research research, bool levelWaiting, UnitControlCommandState state) in levels)
            {
                if (levelWaiting && !Process.Settings.Effective.ShowLockedCommands) continue;
                int authored = C3UnitControlGrid.ResearchCell(research, columns, port);
                levelsAt.TryGetValue(authored, out int offset);
                levelsAt[authored] = offset + 1;
                int preferred = authored % columns + offset < columns ? authored + offset : authored;
                if (levelWaiting) waiting.Add((preferred, state));
                else if (ReserveCell(preferred) is int cell and >= 0) commands[cell] = state;
            }

            // Without Show locked commands they stay hidden, as the
            // original's panel hides them.
            if (Process.Settings.Effective.ShowLockedCommands)
                foreach ((int cell, UnitControlCommandState state) in waiting)
                    if (cell >= 0 && cell < commands.Length && !commands[cell].Visible) commands[cell] = state;

            if (mineOccupants > 0)
            {
                for (int index = 0; index < mineTypes.Count; index++)
                {
                    var type = mineTypes[index];
                    C3NationUnit definition = catalogs.NationUnits.DefinitionAt(type.Definition);
                    string sid = definition.Id.ObjectSid.ToString();
                    commands[index] = new UnitControlCommandState(Process.Hotkeys,
                        index == 0 ? "mine-release" : "mine-release:" + definition.Id,
                        localization?.DisplayName(Text, definition.Id.NationSid.ToString(), sid) ?? sid,
                        IconCatalog.ResolveObjectIcon(sid, isBuilding: false),
                        Text.Key("ui.selection.release_worker.description", "Release one worker from this mine."),
                        enabled: true,
                        count: type.Count.ToString(), command: new(UnitControlCommandKind.ReleaseMineWorkers, definition.Id.ToString()));
                }
                string title = Text.Key("control.btn.unloadall", "Unload all units");
                commands[2 * columns] = new UnitControlCommandState(Process.Hotkeys, "mine-unload-all", title,
                    "hud-material://icons.control.ferryunloadall", title, enabled: true, command: new(UnitControlCommandKind.UnloadMine));
            }

            // An own gate shows open and close, the current state pressed.
            if (EntityManager.HasComponent<C3Gate>(builder))
            {
                bool open = EntityManager.GetComponentData<C3Gate>(builder).Open;
                string openTitle = Text.Key("unitcontrol.gateopen", "Open gates");
                string closeTitle = Text.Key("unitcontrol.gateclose", "Close gates");
                commands[0] = new UnitControlCommandState(Process.Hotkeys, "gate:open", openTitle,
                    "hud-material://icons.control.gateopen", openTitle, enabled: true, selected: open, command: new(UnitControlCommandKind.OpenGate));
                commands[1] = new UnitControlCommandState(Process.Hotkeys, "gate:close", closeTitle,
                    "hud-material://icons.control.gateclose", closeTitle, enabled: true, selected: !open, command: new(UnitControlCommandKind.CloseGate));
            }

            // The original makes the fixed construction menu exclusive with
            // unit controls for one type.
            if (!showConstruction)
            {
                AddCombatCommands(commands, columns);
                AddFormationCommands(commands, columns);
            }

            // Created after the squad buttons, unload all takes the slot of
            // disband.
            if (catalogs.NationUnits.DefinitionAt(catalogOffset).Definition.Transport is C3TransportDefinition)
                AddTransportCommands(commands, columns, catalogs);
            if (upgradeHotkey.Length > 0) BindUpgradeHotkey(commands, upgradeHotkey);
            return InspectCommands(commands, readOnly);
        }

        // A mine's or a mill's upgrade key goes to its first upgrade a click
        // would start, so each press starts the next one and none cancels.
        private void BindUpgradeHotkey(UnitControlCommandState[] commands, string hotkey)
        {
            for (int index = 0; index < commands.Length; index++)
            {
                UnitControlCommandState command = commands[index];
                if (command.Command.Kind != UnitControlCommandKind.Research || !startableResearch.Contains(command.Id!))
                    continue;
                commands[index] = new UnitControlCommandState(Process.Hotkeys, command.Id, command.Title, command.Icon,
                    command.Description, command.Enabled, command.Count, command.Interactive, command.Progress,
                    command.IconOpacity, command.MaskOpacity, command.LevelIcon, command.Tooltip, command.Selected,
                    command.Badge, command.Shortcut, command.ShowProgress, hotkey, command.Owner, command.Command,
                    command.LimitReached, command.ResourceIcon);
                return;
            }
        }

        private UnitControlCommandState IdleEconomyCommand(string id, UnitControlCommandKind kind, string textKey,
            string fallback, string icon, int count) => new(Process.Hotkeys, id, Text.Key(textKey, fallback),
            "hud-material://icons.control." + icon, string.Empty, enabled: count > 0,
            count: count > 0 ? count.ToString() : string.Empty, iconOpacity: count > 0 ? 1f : 0.3f, command: new(kind));

        internal void RefreshFormationAvailability()
        {
            Entity previous = formationLeader;
            formationLeader = Entity.Null;
            formationProfile = null;
            formationTroopCounts.Clear();
            formationDrummer = false;
            C3FormationCatalog catalog = C3WorldCatalogAccess.Get(EntityManager).Formations;
            foreach (Entity entity in selected)
            {
                // An officer whose squad is on its way offers nothing more;
                // another selected officer may.
                if (!EntityManager.Exists(entity) || Predictions?.IsRecruiting(entity) == true) continue;
                int definition = EntityManager.GetComponentData<C3NationUnitIndex>(entity).BlobArrayIndex;
                if (!leaderProfiles.TryGetValue(definition, out formationProfile))
                {
                    var selectable = EntityManager.GetComponentData<C3Selectable>(entity);
                    catalog.TryGetRecruitment(selectable.CountryId.ToString(), selectable.TypeId.ToString(), out formationProfile);
                    leaderProfiles.Add(definition, formationProfile);
                }

                if (formationProfile != null)
                {
                    formationLeader = entity;
                    break;
                }
            }
            if (formationLeader == Entity.Null && selected.Count > 0 &&
                EntityManager.HasComponent<C3SquadRuntime>(selected[0]))
            {
                // After officer death the first ECS entity may be the drummer.
                // Resolve the surviving squad's profile from an ordinary member.
                foreach (Entity member in selected)
                {
                    if (!EntityManager.HasComponent<C3SquadRuntime>(member)) continue;
                    var membership = EntityManager.GetComponentData<C3SquadRuntime>(member);
                    if (membership.SquadId == 0) continue;
                    var key = (EntityManager.GetComponentData<C3NationUnitIndex>(member).BlobArrayIndex,
                        membership.FormationDefinitionId);
                    if (!memberProfiles.TryGetValue(key, out formationProfile))
                    {
                        var unit = EntityManager.GetComponentData<C3Selectable>(member);
                        string country = unit.CountryId.ToString(), type = unit.TypeId.ToString();
                        formationProfile = catalog.Recruitments.FirstOrDefault(profile =>
                            profile.NationSid == country && profile.UnitSids.Contains(type) &&
                            profile.FormationIds.Contains(membership.FormationDefinitionId));
                        memberProfiles.Add(key, formationProfile);
                    }
                    if (formationProfile == null) continue;
                    formationLeader = member;
                    break;
                }
            }
            // The original resets the size offset on leader change.
            if (previous != formationLeader)
            {
                C3PlayerFormationChoice choice = formationLeader != Entity.Null ? restoredFormation ?? new(-1, 0) : new(-1, 0);
                if (formationLeader != Entity.Null) restoredFormation = null;
                formationSizeDecrease = choice.Decrease;
                selectedFormationShape = choice.Shape;
            }
            if (formationLeader == Entity.Null) return;
            var squad = EntityManager.GetComponentData<C3SquadRuntime>(formationLeader);
            if (squad.SquadId != 0) { formationDrummer = true; return; }
            // The free troops within the officer's search radius, by the rule
            // the squad command forms by.
            float radius = C3WorldCatalogAccess.Get(EntityManager).Rules.OfficerSearchRadius;
            C3SquadRecruitment.Candidate leader = RecruitCandidate(formationLeader);
            formationIndex.CollectRadius(leader.Position, radius, formationCandidates);
            recruitCandidates.Clear();
            foreach (Entity entity in formationCandidates)
                if (EntityManager.HasComponent<C3SquadRuntime>(entity) && EntityManager.HasComponent<WorldEntityIdentity>(entity))
                    recruitCandidates.Add(RecruitCandidate(entity));
            formationDrummer = C3SquadRecruitment.Count(leader, recruitCandidates, formationProfile!, radius,
                formationTroopCounts);
        }

        private readonly List<C3SquadRecruitment.Candidate> recruitCandidates = new();

        // The officer the panel offers new squads from, if any.
        internal Entity FormationLeader => formationLeader;

        // A squad's members as the officer would recruit them now from this
        // client's replicas: what a click predicts.
        internal C3SquadCreationResult RecruitFormation(int formationId, C3NationUnitId troop, List<Entity> members)
        {
            members.Clear();
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
            if (formationLeader == Entity.Null || !EntityManager.Exists(formationLeader) || formationProfile == null ||
                !catalogs.Formations.TryGet(formationId, out C3Formation formation))
                return C3SquadCreationResult.InvalidOfficer;
            float radius = catalogs.Rules.OfficerSearchRadius;
            C3SquadRecruitment.Candidate leader = RecruitCandidate(formationLeader);
            formationIndex.CollectRadius(leader.Position, radius, formationCandidates);
            recruitCandidates.Clear();
            foreach (Entity entity in formationCandidates)
                if (EntityManager.HasComponent<C3SquadRuntime>(entity) && EntityManager.HasComponent<WorldEntityIdentity>(entity))
                    recruitCandidates.Add(RecruitCandidate(entity));
            return C3SquadRecruitment.Recruit(leader, recruitCandidates, formationProfile, formation, troop, radius, members);
        }

        private C3SquadRecruitment.Candidate RecruitCandidate(Entity entity) => new()
        {
            Entity = entity,
            Unit = C3WorldCatalogAccess.IdOf(EntityManager, entity),
            Owner = EntityManager.GetComponentData<WorldEntityOwner>(entity).SlotId.Value,
            Position = EntityManager.GetComponentData<LocalTransform>(entity).Position.xz,
            Id = EntityManager.GetComponentData<WorldEntityIdentity>(entity).Id.Value,
            Free = EntityManager.GetComponentData<C3SquadRuntime>(entity).SquadId == 0 &&
                EntityManager.GetComponentData<C3Health>(entity).CurrentHitPoints > 0 &&
                Predictions?.IsRecruiting(entity) != true,
            Guarding = EntityManager.HasComponent<C3ReplicaCombat>(entity) &&
                EntityManager.GetComponentData<C3ReplicaCombat>(entity).Guarding
        };

        // Reads the census taken by BuildState; no second walk of the selection.
        // A ferry lists its passengers by type along the first row, each named
        // and counted, and unloads all from the third while moored; that
        // button, like every control button, has no count.
        // Every selected ferry adds its passengers, as for mines.
        private void AddTransportCommands(UnitControlCommandState[] commands, int columns, C3WorldCatalogs catalogs)
        {
            List<Entity> ferries = SelectedTransports();
            var passengers = Passengers(ferries, catalogs, leaving: true);
            int aboard = 0;
            foreach (var passenger in passengers.Values) aboard += passenger.Count;
            bool moored = ferries.Exists(Moored);
            int column = 0;
            foreach (var (id, count) in passengers.Values)
            {
                if (column >= columns) break;
                string sid = id.ObjectSid.ToString();
                string name = localization?.UnitName(sid) ?? sid;
                commands[column++] = new UnitControlCommandState(Process.Hotkeys, "ferry-unload:" + id, name,
                    "hud-material://icons.unit." + sid, name, enabled: moored, count: count.ToString(), command: new(UnitControlCommandKind.UnloadPassengers, id.ToString()));
            }

            string title = Text.Key("control.btn.unloadall", "Unload all units");
            commands[2 * columns] = new UnitControlCommandState(Process.Hotkeys, "ferry-unload-all", title,
                "hud-material://icons.control.ferryunloadall", title, enabled: C3CommandRules.CanUnload(moored, aboard), command: new(UnitControlCommandKind.UnloadFerry));
        }

        private static C3ResourceKind? MineResource(C3NationUnit definition, C3WorldCatalogs catalogs) =>
            catalogs.Construction.TryGetDefinition(definition.Id, out var construction) &&
            construction.Mine is C3MineDefinition mine
                ? mine.ResourceKind switch
                {
                    C3ResourceDepositKind.Gold => C3ResourceKind.Gold,
                    C3ResourceDepositKind.Iron => C3ResourceKind.Iron,
                    C3ResourceDepositKind.Coal => C3ResourceKind.Coal,
                    _ => throw new ArgumentOutOfRangeException(nameof(mine.ResourceKind))
                }
                : null;

        // The original shares the occupancy text for mines and ferries.
        private string InsideText(Entity entity, C3NationUnit definition, C3WorldCatalogs catalogs)
        {
            int inside, capacity, added;
            string resource = string.Empty;
            if (EntityManager.HasComponent<C3MineAvailability>(entity) &&
                catalogs.Construction.TryGetDefinition(definition.Id, out var construction) &&
                construction.Mine is C3MineDefinition mine)
            {
                C3MineAvailability availability = EntityManager.GetComponentData<C3MineAvailability>(entity);
                inside = availability.OccupantCount;
                capacity = mine.Capacity;
                added = availability.Capacity - capacity;
                resource = UnitControlTooltips.ResourceLabel(Text, MineResource(definition, catalogs)!.Value) + "\n";
            }
            else if (definition.Definition.Transport is C3TransportDefinition transport)
            {
                inside = 0;
                foreach (var passenger in Passengers(new[] { entity }, catalogs, leaving: true).Values) inside += passenger.Count;
                capacity = transport.Capacity;
                C3ResearchHostState host = default;
                OwnerEconomy(entity)?.Hosts.TryGetValue(
                    EntityManager.GetComponentData<WorldEntityIdentity>(entity).Id.Value, out host);
                added = host.AddedTransport;
            }
            else return string.Empty;
            return resource + Text.Key("unitpanel.info.inside", "Inside") + ": " + inside + "\n" +
                Text.Key("unitpanel.info.maxinside", "Max. Inside") + ": " + capacity +
                (added > 0 ? "+" + added : string.Empty);
        }

        // A line per artillery kind the depot houses, the player's pieces
        // against the limit.
        private string ArtilleryLimits(C3NationUnit depot, C3PlayerEconomyState? economy, C3InterfaceLooks looks)
        {
            if (economy == null) return string.Empty;
            string text = string.Empty;
            for (int kind = 0; kind < depot.Definition.ArtilleryDeposits.Count; kind++)
            {
                if (depot.Definition.ArtilleryDeposits[kind] == 0) continue;
                string label = looks.ArtilleryLimit(kind) ??
                    throw new InvalidOperationException($"Unknown artillery kind {kind}.");
                string name = Text.Key(label, label);
                if (text.Length > 0) text += "\n";
                text += name + ": " + Math.Max(economy.ArtilleryCount(kind), 0) + "/" + economy.ArtilleryCapacity(kind);
            }
            return text;
        }

        // Own interior units whose replicated host is one of these ferries, by
        // type; those queued to go ashore only when leaving says so.
        private SortedDictionary<C3NationUnitId, (C3NationUnitId Id, int Count)> Passengers(
            IReadOnlyList<Entity> ferries, C3WorldCatalogs catalogs, bool leaving = false)
        {
            SortedDictionary<C3NationUnitId, (C3NationUnitId, int)> result = new(new C3PassengerOrder());
            CollectIds(ferries);
            using NativeArray<Entity> units = interiorUnits.ToEntityArray(Allocator.Temp);
            foreach (Entity unit in units)
            {
                C3NationUnitIndex index = EntityManager.GetComponentData<C3NationUnitIndex>(unit);
                if (!Aboard(unit, leaving) || !index.IsResolved) continue;
                C3NationUnitId id = catalogs.NationUnits.DefinitionAt(index.BlobArrayIndex - 1).Id;
                result[id] = (id, result.TryGetValue(id, out var entry) ? entry.Item2 + 1 : 1);
            }

            return result;
        }

        // Boarding, landing, mooring and leaving change the selected ferries' panel.
        private (int Moored, int Passengers, int Leaving) TransportFacts(Entity ferry)
        {
            if (!Transport(ferry)) return default;
            List<Entity> ferries = SelectedTransports();
            int moored = 0;
            foreach (Entity selectedFerry in ferries)
                if (Moored(selectedFerry)) moored++;
            CollectIds(ferries);
            int passengers = 0, leaving = 0;
            using NativeArray<Entity> units = interiorUnits.ToEntityArray(Allocator.Temp);
            foreach (Entity unit in units)
            {
                if (Aboard(unit)) passengers++;
                else if (Aboard(unit, leaving: true)) leaving++;
            }
            return (moored, passengers, leaving);
        }

        // A release takes from every selected mine and moored ferry in turn.
        // Each with its occupants of the type, or of any type without one; a
        // ferry's without passengers already queued to go ashore.
        public List<(WorldEntityId Host, int Count)> ReleaseHosts(C3NationUnitId? type)
        {
            List<(WorldEntityId, int)> hosts = new();
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
            foreach (Entity entity in selected)
            {
                if (!EntityManager.Exists(entity) || !Controls(entity)) continue;
                int count = 0;
                if (EntityManager.HasBuffer<C3MineOccupantType>(entity))
                {
                    foreach (C3MineOccupantType entry in EntityManager.GetBuffer<C3MineOccupantType>(entity))
                        if (type == null || catalogs.NationUnits.DefinitionAt(entry.Definition).Id.Equals(type.Value))
                            count += entry.Count;
                }
                else if (Transport(entity) && Moored(entity))
                {
                    foreach (var passenger in Passengers(new[] { entity }, catalogs).Values)
                        if (type == null || passenger.Id.Equals(type.Value)) count += passenger.Count;
                }
                else continue;
                hosts.Add((EntityManager.GetComponentData<WorldEntityIdentity>(entity).Id, count));
            }
            return hosts;
        }

        private bool Transport(Entity entity) =>
            entity != Entity.Null && EntityManager.Exists(entity) &&
            EntityManager.HasComponent<C3ReplicatedUnitActivityStep>(entity) &&
            EntityManager.HasComponent<WorldEntityIdentity>(entity) &&
            EntityManager.HasComponent<C3NationUnitIndex>(entity) &&
            EntityManager.GetComponentData<C3NationUnitIndex>(entity) is { IsResolved: true } definition &&
            C3WorldCatalogAccess.Get(EntityManager).NationUnits
                .DefinitionAt(definition.BlobArrayIndex - 1).Definition.Transport != null;

        private bool Moored(Entity ferry) =>
            EntityManager.GetComponentData<C3ReplicatedUnitActivityStep>(ferry).Moored != 0;

        private List<Entity> SelectedTransports()
        {
            transports.Clear();
            foreach (Entity entity in selected)
                if (Transport(entity)) transports.Add(entity);
            return transports;
        }

        private void CollectIds(IReadOnlyList<Entity> hosts)
        {
            transportIds.Clear();
            foreach (Entity host in hosts) transportIds.Add(EntityManager.GetComponentData<WorldEntityIdentity>(host).Id.Value);
        }

        // In one of the collected hosts and, unless leaving ones count, not
        // queued to go ashore.
        private bool Aboard(Entity unit, bool leaving = false) =>
            transportIds.Contains(EntityManager.GetComponentData<C3Interior>(unit).HostEntityId) &&
            !(!leaving && EntityManager.HasComponent<C3ReplicatedUnitActivityStep>(unit) &&
              EntityManager.GetComponentData<C3ReplicatedUnitActivityStep>(unit).Leaving != 0);

        // A construction menu hides unit controls, so peasants never expose Guard.
        public UnitControlCommandKind? GuardShortcut =>
            selected.Count > 0 && censusGroups.Length == 1 && censusSummary.Value.AllLooseSameType &&
            !censusSummary.Value.Building && !SelectionHasShip() && !HasConstructionMenu(selected[0])
                ? censusSummary.Value.Guarding ? UnitControlCommandKind.CancelGuard : UnitControlCommandKind.Guard
                : null;

        private bool HasConstructionMenu(Entity entity)
        {
            if (!EntityManager.Exists(entity) || !EntityManager.HasComponent<C3NationUnitIndex>(entity)) return false;
            C3NationUnitIndex index = EntityManager.GetComponentData<C3NationUnitIndex>(entity);
            if (!index.IsResolved) return false;
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
            int offset = index.BlobArrayIndex - 1;
            return offset >= 0 && offset < catalogs.NationUnits.Count &&
                catalogs.Construction.TryGetMenu(catalogs.NationUnits.DefinitionAt(offset).Id, out _);
        }

        private void AddCombatCommands(UnitControlCommandState[] commands, int columns, bool roster = false)
        {
            CensusSummary summary = censusSummary.Value;
            // Ships never guard: the original's guard button needs shipscount=0.
            if (!roster && GuardShortcut is UnitControlCommandKind guardCommand)
            {
                bool guarding = guardCommand == UnitControlCommandKind.CancelGuard;
                string title = Text.Key(guarding ? "control.btn.cancelguard" : "control.btn.guard", guarding ? "Cancel guard" : "Guard");
                commands[columns + 1] = new UnitControlCommandState(Process.Hotkeys, guarding ? "unit:cancelguard" : "unit:guard", title,
                    guarding ? "hud-material://icons.control.disableattack" : "hud-material://icons.control.guard", title, enabled: true,
                    shortcut: "G", command: new(guarding ? UnitControlCommandKind.CancelGuard : UnitControlCommandKind.Guard));
            }
            if (!roster && selected.Count > 0 && summary.AllSameCountryType)
            {
                var index = EntityManager.GetComponentData<C3NationUnitIndex>(selected[0]);
                var catalog = definitionCatalog.GetSingleton<C3NationUnitCatalogReference>();
                if (index.IsResolved && C3GroundFire.Allowed(ref catalog.Blob.Value.DefinitionAt(index.BlobArrayIndex)))
                {
                    string title = Text.Key("control.btn.artillerypreparation", "Artillery preparation");
                    // Area fire replaces Guard in their shared cell.
                    commands[columns + 1] = new UnitControlCommandState(Process.Hotkeys, "unit:attackpoint", title,
                        "hud-material://icons.control.artillerypreparation", title, enabled: true, shortcut: "R", command: new(UnitControlCommandKind.GroundAttack));
                }
            }
            if (summary.Building && roster) return;
            bool armed = summary.Armed, hold = summary.Hold, release = summary.Release;
            bool acquire = summary.Acquire, disable = summary.Disable;
            C3SquadRuntime holdSquad = summary.HoldSquad;
            byte holdProgress = holdSquad.HoldProgress(ViewTick());
            if (!summary.Building && !roster && summary.CanPatrol && !summary.HasSquad &&
                patrolEnabled())
            {
                string title = Text.Key("control.btn.patrol", "Patrol");
                commands[columns + 2] = new UnitControlCommandState(Process.Hotkeys, "unit:patrol", title,
                    "hud-material://icons.control.patrol", title, enabled: true, shortcut: "P", command: new(UnitControlCommandKind.Patrol));
            }
            if (!armed) return;
            (string Id, UnitControlCommandKind Kind)[] actions =
            {
                ("hold", UnitControlCommandKind.HoldPosition), ("release", UnitControlCommandKind.ReleasePosition),
                ("attackmove", UnitControlCommandKind.AttackMove), ("enableattack", UnitControlCommandKind.EnableAttack),
                ("disableattack", UnitControlCommandKind.DisableAttack)
            };
            string[] icons = { "holdposition", "freeposition", "gowithattack", "enableattack", "disableattack" };
            string[] hints = { "holdposition", "cancelholdposition", "gowithattack", "enableattack", "disableattack" };
            // Armed buildings keep only the attack toggles at (4,2)/(5,2). The
            // 18th-century fleet's ships use those port cells, so a toggle then
            // takes the row's next free cell.
            for (int i = summary.Building ? 3 : 0; i < actions.Length; i++)
            {
                string title = Text.Key("control.btn." + hints[i], hints[i]);
                int cell = 2 * columns + i + 1;
                for (int column = 0; commands[cell].Visible && column < columns; column++) cell = 2 * columns + column;
                if (commands[cell].Visible) continue;
                if (i == 0 && holdSquad.HoldTicks != 0) holdMeter = (cell, holdSquad);
                commands[cell] = new UnitControlCommandState(Process.Hotkeys, "unit:" + actions[i].Id, title,
                    "hud-material://icons.control." + icons[i], title, enabled: armed,
                    progress: i == 0 ? holdProgress / 255f : 0,
                    selected: i switch { 0 => hold, 1 => release, 3 => acquire, 4 => disable, _ => false },
                    shortcut: i switch { 0 => "S", 1 => "C", 2 => "A", 3 => "E", 4 => "D", _ => "" }, command: new(actions[i].Kind));
            }
        }

        // A ship's squad is a water squad, which the original never counts
        // as a squad: no fill or disband.
        private bool SelectionHasShip()
        {
            foreach (Entity entity in selected)
            {
                if (EntityManager.Exists(entity) &&
                    EntityManager.GetComponentData<C3Selectable>(entity).Group == C3SelectionGroup.Ship)
                    return true;
            }

            return false;
        }

        private void AddFormationCommands(UnitControlCommandState[] commands, int columns)
        {
            if (selected.Count > 0 && EntityManager.HasComponent<C3SquadRuntime>(selected[0]) &&
                EntityManager.GetComponentData<C3Selectable>(selected[0]).Group != C3SelectionGroup.Ship)
            {
                var membership = EntityManager.GetComponentData<C3SquadRuntime>(selected[0]);
                if (membership.SquadId != 0 && censusSummary.Value.AllSameSquad)
                {
                    commands[columns] = new UnitControlCommandState(Process.Hotkeys, "squad:fill",
                        Text.Key("control.btn.fillform", "Fill squad"), "hud-material://icons.control.fillformation", "",
                        enabled: true, shortcut: "F", command: new(UnitControlCommandKind.FillSquad));
                    commands[2 * columns] = new UnitControlCommandState(Process.Hotkeys, "squad:disband",
                        Text.Key("control.btn.squaddisband", "Disband squad"), "hud-material://icons.control.dismissformation", "", enabled: true, command: new(UnitControlCommandKind.DisbandSquad));
                }
            }
            if (formationLeader == Entity.Null || !EntityManager.Exists(formationLeader)) return;
            var catalogs = C3WorldCatalogAccess.Get(EntityManager);
            var unit = EntityManager.GetComponentData<C3Selectable>(formationLeader);
            var profile = formationProfile;
            if (profile == null) return;
            var definitionIndex = EntityManager.GetComponentData<C3NationUnitIndex>(formationLeader);
            var definition = catalogs.NationUnits.DefinitionAt(definitionIndex.BlobArrayIndex - 1);
            var squad = EntityManager.GetComponentData<C3SquadRuntime>(formationLeader);
            CensusSummary summary = censusSummary.Value;
            C3Selectable firstSelected = EntityManager.GetComponentData<C3Selectable>(selected[0]);
            bool mixed = squad.SquadId != 0
                ? !summary.AllSameSquad || summary.FirstSquad != squad.SquadId
                : !summary.AllSameCountryType || !firstSelected.TypeId.Equals(unit.TypeId) ||
                  !firstSelected.CountryId.Equals(unit.CountryId);
            if (mixed) return;
            int available = 0;
            if (squad.SquadId != 0 && catalogs.Formations.TryGet(squad.FormationDefinitionId, out var current))
                available = current.UnitCount;
            C3InterfaceLooks looks = catalogs.Rules.Interface;
            bool cavalry = looks.HorseUsages.Contains(definition.Definition.Usage);
            bool needsDrummer = catalogs.Formations.TryGet(profile.FormationMasks[0][0], out var firstMask) &&
                C3SquadRecruitment.NeedsDrummer(profile, firstMask);
            bool hasDrummer = !needsDrummer || formationDrummer;
            formationMaximumDecrease = 0;
            for (int kind = 0; kind < profile.FormationMasks.Count; kind++)
            {
                if (kind > 0 && definition.Definition.Artillery) break;
                var masks = profile.FormationMasks[kind];
                if (kind >= looks.FormationButtons.Count) break;
                C3FormationButtonsView buttons = looks.FormationButtons[kind];
                C3FormationButtonView button = cavalry ? buttons.Horse : buttons.Foot;
                int row = button.Row;
                string title = Text.Key(button.Title, button.Title);
                string hint = hasDrummer ? title : Text.Key("control.btn.createsquad.requiredrummer", "A drummer is required.");
                int fitting = -1;
                if (squad.SquadId != 0)
                    for (int k = 0; k < masks.Count; k++)
                        if (catalogs.Formations.TryGet(masks[k], out var mask) && mask.UnitCount <= available) fitting = k;
                if (squad.SquadId != 0 && fitting < 0)
                    hint = Text.Key("control.btn.createsquad.requiremoreunits", "More units are required.");
                commands[row * columns + 6] = new UnitControlCommandState(Process.Hotkeys,
                    squad.SquadId == 0 ? "formation-shape:" + kind : "formation:" + (fitting < 0 ? 0 : masks[fitting]),
                    title, button.Icon, hint,
                    enabled: !mixed && hasDrummer && (squad.SquadId == 0 || fitting >= 0),
                    iconOpacity: hasDrummer ? 1f : 0.5f, maskOpacity: hasDrummer ? 0f : 0.5f,
                    tooltip: C3TooltipContent.Text(hint),
                    hotkeyId: buttons.Hotkey, command: new(squad.SquadId == 0 ? UnitControlCommandKind.FormationShape : UnitControlCommandKind.SetFormation,
                        squad.SquadId == 0 ? kind.ToString() : (fitting < 0 ? 0 : masks[fitting]).ToString()));
                if (squad.SquadId != 0 || selectedFormationShape != kind || !hasDrummer || mixed) continue;
                // One tile per profile troop SID, on the selected shape row.
                for (int j = 0; j < profile.UnitSids.Count; j++)
                {
                    string sid = profile.UnitSids[j];
                    formationTroopCounts.TryGetValue(sid, out int count);
                    fitting = -1;
                    for (int k = 0; k < masks.Count; k++)
                        if (catalogs.Formations.TryGet(masks[k], out var mask) &&
                            C3SquadRecruitment.CanForm(profile, mask, count, formationDrummer)) fitting = k;
                    formationMaximumDecrease = math.max(formationMaximumDecrease, fitting);
                    int chosen = fitting < 0 ? -1 : math.max(0, fitting - formationSizeDecrease);
                    int x = Screen.width < 1152 ? 5 - j : 7 + j;
                    int y = Screen.width < 1152 ? 0 : row;
                    if (x < 0 || x >= columns) break;
                    C3Formation formation = default;
                    if (chosen >= 0) catalogs.Formations.TryGet(masks[chosen], out formation);
                    string name = localization?.UnitName(sid) ?? sid;
                    commands[y * columns + x] = new UnitControlCommandState(Process.Hotkeys,
                        "formation-unit:" + formation.Id + ":" + sid, name, IconCatalog.ResolveObjectIcon(sid, isBuilding: false),
                        name, enabled: chosen >= 0, count: chosen < 0 ? "" : formation.UnitCount.ToString(), command: new(UnitControlCommandKind.CreateSquad, formation.Id + ":" + sid));
                }
            }
            if (squad.SquadId == 0 && selectedFormationShape >= 0 && hasDrummer && formationMaximumDecrease > 0)
            {
                bool decrease = formationSizeDecrease < formationMaximumDecrease;
                bool increase = formationSizeDecrease > 0;
                commands[columns + 4] = new UnitControlCommandState(Process.Hotkeys, "formation-size:decrease",
                    decrease ? Text.Key("control.btn.officerdecreasesize", "Decrease formation size") : "",
                    "hud-material://icons.control.decreaseformationsize", "", enabled: decrease, iconOpacity: decrease ? 1f : 0.3f, command: new(UnitControlCommandKind.FormationSize, "1"));
                commands[columns + 5] = new UnitControlCommandState(Process.Hotkeys, "formation-size:increase",
                    increase ? Text.Key("control.btn.officerincreasesize", "Increase formation size") : "",
                    "hud-material://icons.control.increaseformationsize", "", enabled: increase, iconOpacity: increase ? 1f : 0.3f, command: new(UnitControlCommandKind.FormationSize, "-1"));
            }
        }

        private string? RootError(C3EconomyBlockReason reason) => reason switch
        {
            C3EconomyBlockReason.InsufficientResources => LocalizedLog("log.notenoughres", "Insufficient resources: %s1%"),
            C3EconomyBlockReason.PopulationLimit => Text.Key("log.populationlimitreached", "Unit limit has been reached!"),
            C3EconomyBlockReason.WorldObjectLimit => Text.Key("log.populationlimitreached", "Unit limit has been reached!"),
            _ => null
        };

        private string? LimitError(C3EconomyBlockReason reason, C3PlayerEconomyState? economy,
            C3NationUnitId id, string lockSid, int lockCount, int artilleryKind)
        {
            if (economy != null) C3EconomyRules.UnitLock(economy, id, ref lockSid, ref lockCount);
            return reason switch
            {
                C3EconomyBlockReason.QuantityLimit => string.Format(Text.Key("ui.economy.limit_reached", "Limit reached: {0}/{1}"),
                    economy!.Count(new C3NationUnitId(id.NationSid.ToString(), lockSid)).All, lockCount),
                C3EconomyBlockReason.ArtilleryLimit => string.Format(Text.Key("ui.economy.limit_reached", "Limit reached: {0}/{1}"),
                    economy!.ArtilleryCount(artilleryKind), economy.ArtilleryCapacity(artilleryKind)),
                _ => null
            };
        }

        private string LocalizedLog(string key, string fallback) =>
            Text.Key(key, fallback).Replace("%s1%", string.Empty).TrimEnd(':', ' ');

        private bool EnsureLocalization()
        {
            string locale = Process.Settings.Current.Locale;
            if (localizationLoaded && localizationLocale == locale)
            {
                return false;
            }

            localizationLoaded = true;
            localizationLocale = locale;
            localization = null;
            definitionTexts.Clear();
            nextHudRefresh = 0;
            try
            {
                localization = C3UnitControlLocalization.Load(
                    !string.IsNullOrWhiteSpace(gameRoot)
                        ? gameRoot
                        : Process.Install.ResolveGameRoot(),
                    locale, iconCatalog?.Addons);
            }
            catch (Exception exception)
            {
                Debug.LogWarning(
                    "C3 unit names are unavailable: " + exception.Message);
            }
            return true;
        }

        private string Icon(C3Selectable selectable)
        {
            return IconCatalog.ResolveObjectIcon(
                selectable.TypeId.ToString(),
                selectable.Group == C3SelectionGroup.Building);
        }

        private readonly struct TypeProjection
        {
            public TypeProjection(string name, string icon, int count, string badge, string resourceIcon)
            {
                Name = name;
                Icon = icon;
                Count = count;
                Badge = badge;
                ResourceIcon = resourceIcon;
            }

            public string Name { get; }
            public string Icon { get; }
            public int Count { get; }
            public string Badge { get; }
            public string ResourceIcon { get; }
        }
    }
}
