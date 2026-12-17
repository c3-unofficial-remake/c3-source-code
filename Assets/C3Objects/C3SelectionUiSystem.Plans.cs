// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3Gameplay;
using C3UI.Controls.Hud;
using C3UI.Screens.Statistics;
using C3UI.Screens.UnitControl;
using C3Replication;
using C3World;
using Unity.Collections;
using Unity.Entities;

namespace C3Objects
{
    public partial class C3SelectionUiSystem
    {
        // The local player's plan queue (C3PlanQueue). It lives with this
        // client world; the player-view track carries it to replays, saves
        // and rejoins.
        public C3PlanQueue Plans { get; } = new();

        private EntityQuery planProducers;
        private EntityQuery planSites;
        private EntityQuery planHosts;
        private int shownPlanRevision = -1;
        private float nextPlanRefresh;
        private readonly List<C3ResourceCost> planPrice = new();
        // One side's work under way, gathered once a refresh: per product the
        // orders queued and the furthest being made, per building the
        // unfinished sites and the furthest of them.
        private readonly Dictionary<C3NationUnitId, (int Queued, float? Progress)> planOrders = new();
        private readonly Dictionary<C3NationUnitId, (int Sites, float Progress)> planBuildings = new();
        private readonly HashSet<C3NationUnitId> plannedProducts = new();
        // Of each thing's work under way, what the items drawn so far this
        // refresh have not taken: the first item of a thing in the queue
        // takes it first.
        private readonly Dictionary<(UnitControlCommandKind, string), int> underwayLeft = new();
        // A production option of each product, for its time; the catalog
        // never changes in a match.
        private Dictionary<C3NationUnitId, C3ProductionOption>? productOptions;
        private EntityQuery planPredictedSites;
        private readonly List<(C3NationUnitId Building, Unity.Mathematics.float2 At)> planSiteSpots = new();
        // Closer than any two sites of one building can stand: a cell or two
        // of the server's adjustment.
        private const float SameSiteDistance = 2f;
        // The side's completed kinds of object, gathered once a refresh: what
        // it has to make things with.
        private readonly List<C3NationUnitId> planOwned = new();
        private int reportedPlanRevision = -1;
        // The country whose making the queue counted last: another one's
        // totals say nothing about what was made since.
        private PlayerSlotId observedPlanSlot;
        // Of each planned upgrade made per host: the completions seen so far,
        // the hosts last seen running it, and when each host that stopped did
        // so. A stopped host stays under way until its completion arrives
        // with the statistics, or the hold runs out for a cancel or a loss.
        private readonly Dictionary<C3ResearchId, int> upgradeCompletions = new();
        private readonly Dictionary<C3ResearchId, HashSet<ulong>> upgradeRunning = new();
        private readonly Dictionary<C3ResearchId, List<double>> upgradeFinishing = new();
        // Completions that arrived before their host was seen to stop, so
        // that host's stop is not held again.
        private readonly Dictionary<C3ResearchId, List<double>> upgradeEarly = new();
        // The statistics carrying a completion are published each second.
        private const double FinishingHoldTicks = 32 * 3;
        private IReadOnlyList<C3PlayerPlanItem> reportedPlans = Array.Empty<C3PlayerPlanItem>();
        // A followed player's queue, and its side.
        private IReadOnlyList<C3PlayerPlanItem>? followedPlans;
        private PlayerSlotId followedPlansSlot;

        private void CreatePlanQueries()
        {
            planProducers = GetEntityQuery(ComponentType.ReadOnly<C3ProductionReplicaState>(),
                ComponentType.ReadOnly<C3ProductionReplicaEntry>(), ComponentType.ReadOnly<WorldEntityOwner>());
            planSites = GetEntityQuery(ComponentType.ReadOnly<C3ConstructionSite>(),
                ComponentType.ReadOnly<WorldEntityOwner>(), ComponentType.ReadOnly<C3NationUnitIndex>());
            planPredictedSites = GetEntityQuery(ComponentType.ReadOnly<C3PredictedSite>(),
                ComponentType.ReadOnly<Unity.Transforms.LocalTransform>());
            // Research hosts are buildings and the units that host their own
            // upgrades.
            planHosts = GetEntityQuery(ComponentType.ReadOnly<WorldEntityOwner>(), ComponentType.ReadOnly<C3NationUnitIndex>(),
                ComponentType.ReadOnly<WorldEntityIdentity>());
            Plans.CountableWhen = command => command.Kind != UnitControlCommandKind.Research ||
                TryResearch(command.Value, C3WorldCatalogAccess.Get(EntityManager), out C3Research? research) &&
                PerHost(research);
        }

        // Whether a click on a plan item can make it now, as its unit control
        // cell would, and for a research the host it starts on. The click acts
        // as if everything the player owns were selected, unless the
        // selection holds hosts that support it: then only those. Among them the host is picked as the cell picks it
        // for that selection; the click makes one, so a building's own
        // upgrade starts on one host. A building needs selected builders whose
        // menu has it; a unit's producer is the command controller's to pick,
        // with the cell's own code. False when it cannot be made now: a
        // requirement or era missing, no host that can, or a price the stock
        // cannot pay where the unit control's cell refuses the click for it.
        // A unit's cell takes the click whatever the price and the server
        // answers the shortfall, so a unit is not held back by it.
        public bool TryPlanAction(UnitControlCommand command, out WorldEntityId host)
        {
            host = default;
            C3LocalEconomyState? replica = LocalEconomy();
            if (replica == null || !LocalPlayer.PrimarySlot.IsValid) return false;
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
            C3PlayerResourceLedger stock = LocalStock();
            switch (command.Kind)
            {
                case UnitControlCommandKind.Produce:
                {
                    if (!TryObject(command.Value, out C3NationUnitId product) ||
                        ProductOption(product, catalogs) is not { } option) return false;
                    C3EconomyBlockReason reason = C3EconomyRules.ObjectAccess(replica.Player, catalogs, product,
                        option.UnitLockId, option.UnitLockCount);
                    // A limit reached leaves the cell clickable: the server
                    // reports it.
                    return reason is C3EconomyBlockReason.None or C3EconomyBlockReason.QuantityLimit or
                        C3EconomyBlockReason.ArtilleryLimit;
                }
                case UnitControlCommandKind.Research:
                {
                    if (!TryResearch(command.Value, catalogs, out C3Research? research) ||
                        !stock.CanAfford(research.Costs)) return false;
                    C3ResearchId researchId = research.Id;
                    bool Supports(Entity entity) => EntityManager.Exists(entity) && Controls(entity) && Alive(entity) &&
                        ResearchHost(entity) && Hosts(catalogs.Research, entity, researchId);
                    List<Entity> candidates = selected.Where(Supports).ToList();
                    // A gate opens only from a lone selected piece of wall.
                    if (candidates.Count == 0 && research.Effect is not C3ResearchEffect.BuildGate)
                    {
                        using NativeArray<Entity> owned = planHosts.ToEntityArray(Allocator.Temp);
                        candidates.AddRange(owned.Where(Supports));
                    }
                    if (!TryResearchHosts(researchId, false, candidates, out WorldEntityId[] hosts)) return false;
                    host = hosts[0];
                    replica.Hosts.TryGetValue(host.Value, out C3ResearchHostState state);
                    if (Predictions != null) state = Predictions.ResearchHost(host.Value, state);
                    return C3EconomyRules.ResearchAccess(replica.Player, catalogs.Research, research, state) ==
                        C3EconomyBlockReason.None;
                }
                case UnitControlCommandKind.Build:
                {
                    if (!TryObject(command.Value, out C3NationUnitId building) ||
                        !catalogs.Construction.TryGetDefinition(building, out C3ConstructionDefinition? definition) ||
                        C3EconomyRules.ObjectAccess(replica.Player, catalogs, building, definition.UnitLockId,
                            definition.UnitLockCount) != C3EconomyBlockReason.None ||
                        !stock.CanAfford(C3EconomyRules.CurrentPrice(replica.Player, catalogs, building))) return false;
                    foreach (Entity entity in selected)
                        if (EntityManager.Exists(entity) && Controls(entity) && EntityManager.HasComponent<C3NationUnitIndex>(entity) &&
                            catalogs.Construction.TryGetMenu(C3WorldCatalogAccess.IdOf(EntityManager, entity), out var menu) &&
                            menu.Any(slot => slot.Definition.Id.Equals(building))) return true;
                    return false;
                }
                default:
                    return false;
            }
        }

        // Whether a click on the item would act, without looking for its host
        // among everything owned on each refresh: the click itself does.
        private bool PlanReady(UnitControlCommand command, C3LocalEconomyState replica, C3WorldCatalogs catalogs,
            C3PlayerResourceLedger stock)
        {
            if (command.Kind != UnitControlCommandKind.Research) return TryPlanAction(command, out _);
            if (!TryResearch(command.Value, catalogs, out C3Research? research) || !stock.CanAfford(research.Costs)) return false;
            if (research.Scope == C3ResearchScope.Host) return true;
            C3PlayerResearchStatus status = replica.Player.Research(research);
            return status.Availability != C3ResearchAvailability.Completed && status.HostId == 0;
        }

        // What the local player lacks of each resource, in resource order, to
        // make a command's unit, building or research now; null for any other
        // command.
        public uint[]? Lacking(UnitControlCommand command)
        {
            if (LocalEconomy() is not { } replica) return null;
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
            IReadOnlyList<C3ResourceCost> costs;
            if (command.Kind is UnitControlCommandKind.Produce or UnitControlCommandKind.Build &&
                TryObject(command.Value, out C3NationUnitId id))
                costs = C3EconomyRules.CurrentPrice(replica.Player, catalogs, id);
            else if (command.Kind == UnitControlCommandKind.Research && TryResearch(command.Value, catalogs, out C3Research? research))
                costs = research.Costs;
            else return null;
            C3PlayerResourceLedger stock = LocalStock();
            var need = new long[6];
            foreach (C3ResourceCost cost in costs) need[(int)cost.Kind] += cost.Amount;
            var lacking = new uint[need.Length];
            for (int kind = 0; kind < need.Length; kind++)
            {
                int held = (C3ResourceKind)kind switch
                {
                    C3ResourceKind.Food => stock.Food,
                    C3ResourceKind.Wood => stock.Wood,
                    C3ResourceKind.Stone => stock.Stone,
                    C3ResourceKind.Gold => stock.Gold,
                    C3ResourceKind.Iron => stock.Iron,
                    _ => stock.Coal
                };
                lacking[kind] = (uint)Math.Clamp(need[kind] - held, 0, uint.MaxValue);
            }
            return lacking;
        }

        // Whether the local player may not make a command's unit, building or
        // research yet for want of a building or research, and those it still
        // lacks, as "unit:nation/id" or "research:nation/id".
        public bool Locked(UnitControlCommand command, out string[] needs)
        {
            needs = Array.Empty<string>();
            if (LocalEconomy() is not { } replica) return false;
            C3PlayerEconomyState economy = replica.Player;
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
            C3EconomyBlockReason reason;
            IReadOnlyList<C3Prerequisite> prerequisites;
            IReadOnlyList<C3Research>? unlockers = null;
            if (command.Kind is UnitControlCommandKind.Produce or UnitControlCommandKind.Build &&
                TryObject(command.Value, out C3NationUnitId id))
            {
                (string lockId, int lockCount) = command.Kind == UnitControlCommandKind.Build &&
                    catalogs.Construction.TryGetDefinition(id, out C3ConstructionDefinition? construction)
                        ? (construction.UnitLockId, construction.UnitLockCount)
                        : ProductOption(id, catalogs) is { } option ? (option.UnitLockId, option.UnitLockCount) : (string.Empty, 0);
                reason = C3EconomyRules.ObjectAccess(economy, catalogs, id, lockId, lockCount);
                prerequisites = catalogs.Economy.Get(id).Prerequisites;
                if (reason == C3EconomyBlockReason.Disabled) unlockers = C3EconomyRules.ObjectUnlockers(economy, catalogs, id);
            }
            else if (command.Kind == UnitControlCommandKind.Research && TryResearch(command.Value, catalogs, out C3Research? research))
            {
                reason = C3EconomyRules.ResearchAccess(economy, catalogs.Research, research, default);
                prerequisites = research.Prerequisites;
            }
            else return false;
            if (reason is not (C3EconomyBlockReason.Disabled or C3EconomyBlockReason.MissingBuilding or
                C3EconomyBlockReason.MissingResearch)) return false;
            var missing = new List<string>();
            foreach (C3Prerequisite prerequisite in prerequisites)
                switch (prerequisite)
                {
                    case C3Prerequisite.CompletedObject building when economy.Count(building.Definition).Completed == 0:
                        missing.Add("unit:" + building.Definition.NationSid + "/" + building.Definition.ObjectSid);
                        break;
                    case C3Prerequisite.CompletedResearch completed when catalogs.Research.TryGet(completed.Research, out C3Research? needed) &&
                        economy.Research(needed).Availability != C3ResearchAvailability.Completed:
                        missing.Add("research:" + completed.Research.NationSid + "/" + completed.Research.ResearchSid);
                        break;
                }
            if (unlockers != null)
                foreach (C3Research unlocker in unlockers)
                {
                    string need = "research:" + unlocker.Id.NationSid + "/" + unlocker.Id.ResearchSid;
                    if (!missing.Contains(need)) missing.Add(need);
                }
            needs = missing.ToArray();
            return true;
        }

        // The local player's resources as the client shows them.
        private C3PlayerResourceLedger LocalStock()
        {
            TryGetLocalResourceState(out C3LocalPlayerResourceState local);
            return new C3PlayerResourceLedger
            {
                Food = local.Food, Wood = local.Wood, Stone = local.Stone, Gold = local.Gold, Iron = local.Iron, Coal = local.Coal
            };
        }

        private bool Alive(Entity entity) => !EntityManager.HasComponent<C3LifeState>(entity) ||
            EntityManager.GetComponentData<C3LifeState>(entity).IsAlive;

        // A research under way on it, a start this client sent included.
        public bool Researching(Entity building) => ResearchBusy(building, LocalEconomy());

        // The next refresh redraws the queue whatever the cadence.
        internal void RefreshPlans() => shownPlanRevision = -1;

        // The queue as the player-view track carries it: a new list after
        // each change, by match catalog numbers.
        public IReadOnlyList<C3PlayerPlanItem> PlanReport()
        {
            if (reportedPlanRevision == Plans.Revision) return reportedPlans;
            reportedPlanRevision = Plans.Revision;
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
            var report = new List<C3PlayerPlanItem>(Plans.Items.Count);
            foreach (C3PlanItem item in Plans.Items)
            {
                if (report.Count == C3PlayerViewSample.MaximumPlans) break;
                if (!TryPlanItem(item.Command, catalogs, out C3PlayerPlanItem plan)) continue;
                plan.Count = Math.Min(item.Count, C3PlayerViewSample.MaximumPlanCount);
                plan.Pinned = item.Pinned;
                report.Add(plan);
            }
            return reportedPlans = report.AsReadOnly();
        }

        // A save or rejoin resumes the queue this player last reported.
        public void RestorePlans(IReadOnlyList<C3PlayerPlanItem> restored) =>
            Plans.Restore(PlanCommands(restored, C3WorldCatalogAccess.Get(EntityManager)));

        // A followed player's queue in place of the viewer's; none gives the
        // viewer's back.
        public void FollowPlans(IReadOnlyList<C3PlayerPlanItem>? plans, PlayerSlotId slot)
        {
            if (ReferenceEquals(plans, followedPlans) && slot == followedPlansSlot) return;
            followedPlans = plans;
            followedPlansSlot = slot;
            shownPlanRevision = -1;
        }

        private static bool TryPlanItem(UnitControlCommand command, C3WorldCatalogs catalogs, out C3PlayerPlanItem plan)
        {
            plan = default;
            int slash = command.Value.IndexOf('/');
            if (slash <= 0 || slash >= command.Value.Length - 1) return false;
            string nation = command.Value[..slash], sid = command.Value[(slash + 1)..];
            if (command.Kind == UnitControlCommandKind.Research)
            {
                var research = new C3ResearchId(nation, sid);
                if (!catalogs.Research.TryGet(research, out _)) return false;
                plan = new C3PlayerPlanItem { Kind = C3PlayerPlanKind.Research, Definition = catalogs.Match.ResearchIndex(research) };
                return true;
            }
            var id = new C3NationUnitId(nation, sid);
            if (!catalogs.NationUnits.TryGet(id, out _)) return false;
            plan = new C3PlayerPlanItem
            {
                Kind = command.Kind == UnitControlCommandKind.Build ? C3PlayerPlanKind.Building : C3PlayerPlanKind.Unit,
                Definition = catalogs.Match.Index(id).Value
            };
            return true;
        }

        // What the numbers name in this match; a number it lacks is left out.
        private static IEnumerable<(UnitControlCommand Command, int Count, bool Pinned)> PlanCommands(
            IReadOnlyList<C3PlayerPlanItem> plans, C3WorldCatalogs catalogs)
        {
            foreach (C3PlayerPlanItem plan in plans)
            {
                string value;
                if (plan.Kind == C3PlayerPlanKind.Research)
                {
                    if (plan.Definition >= catalogs.Match.ResearchCount) continue;
                    value = catalogs.Match.Research(plan.Definition).ToString();
                }
                else
                {
                    var index = new C3NationUnitIndex { Value = plan.Definition };
                    if (!index.IsResolved || index.Value > catalogs.Match.Definitions.Count) continue;
                    value = catalogs.Match.Definition(index).ToString();
                }
                UnitControlCommandKind kind = plan.Kind switch
                {
                    C3PlayerPlanKind.Research => UnitControlCommandKind.Research,
                    C3PlayerPlanKind.Building => UnitControlCommandKind.Build,
                    _ => UnitControlCommandKind.Produce
                };
                yield return (new UnitControlCommand(kind, value), plan.Count, plan.Pinned);
            }
        }

        // At the panel's progress cadence, and at once after an edit.
        private void UpdatePlans()
        {
            if (Plans.Revision == shownPlanRevision && UnityEngine.Time.time < nextPlanRefresh) return;
            nextPlanRefresh = UnityEngine.Time.time + progressInterval;
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
            if (followedPlans != null)
            {
                var items = new List<C3HudPlanItem>();
                GatherUnderway(followedPlansSlot, PlanCommands(followedPlans, catalogs).Select(plan => plan.Command));
                if (C3ClientReplicationReceiveSystem.EconomyOf(EntityManager, followedPlansSlot.Value) is { } followed)
                    foreach (var (command, count, pinned) in PlanCommands(followedPlans, catalogs))
                        items.Add(PlanItem(command, count, pinned, followed, catalogs, followed.Resources));
                shownPlanRevision = Plans.Revision;
                UnitControl.ApplyPlans(items);
                return;
            }
            // The queue is a helper the original lacks: under the Helpers
            // rule Off it shows nothing and counts nothing made meanwhile;
            // a save still keeps it.
            C3LocalEconomyState? replica = LocalEconomy();
            if (Process.Settings.HelpersOff || replica == null || !LocalPlayer.PrimarySlot.IsValid)
            {
                if (Plans.Items.Count > 0 || shownPlanRevision != Plans.Revision) UnitControl.ApplyPlans(Array.Empty<C3HudPlanItem>());
                shownPlanRevision = Plans.Revision;
                return;
            }
            if (observedPlanSlot != LocalPlayer.PrimarySlot)
            {
                observedPlanSlot = LocalPlayer.PrimarySlot;
                Plans.ForgetMade();
                upgradeCompletions.Clear();
                upgradeRunning.Clear();
                upgradeFinishing.Clear();
                upgradeEarly.Clear();
            }
            TrackUpgrades(replica, catalogs);
            for (int index = Plans.Items.Count - 1; index >= 0; index--)
            {
                // What the catalogs no longer know cannot be told made.
                if (!TryMade(Plans.Items[index].Command, replica, catalogs, out _)) Plans.Drop(index);
            }
            foreach (UnitControlCommand command in Plans.Items.Select(item => item.Command).Distinct().ToArray())
                if (TryMade(command, replica, catalogs, out int made)) Plans.Observe(command, made);
            GatherUnderway(LocalPlayer.PrimarySlot, Plans.Items.Select(item => item.Command));
            TryGetLocalResourceState(out C3LocalPlayerResourceState local);
            var stock = new C3PlayerResourceLedger
            {
                Food = local.Food, Wood = local.Wood, Stone = local.Stone, Gold = local.Gold, Iron = local.Iron, Coal = local.Coal
            };
            var shown = new C3HudPlanItem[Plans.Items.Count];
            for (int index = 0; index < shown.Length; index++)
            {
                C3PlanItem item = Plans.Items[index];
                shown[index] = PlanItem(item.Command, item.Count, item.Pinned, replica, catalogs, stock);
            }
            shownPlanRevision = Plans.Revision;
            UnitControl.ApplyPlans(shown);
        }

        private C3HudPlanItem PlanItem(UnitControlCommand command, int count, bool pinned,
            C3LocalEconomyState replica, C3WorldCatalogs catalogs, C3PlayerResourceLedger stock)
        {
            EnsureLocalization();
            planPrice.Clear();
            float? progress = null;
            int underway = 0;
            string icon = string.Empty, title = command.Value;
            C3UI.Controls.C3TooltipContent? tooltip = null;
            bool available = true;
            string badge = string.Empty;
            if (command.Kind == UnitControlCommandKind.Research)
            {
                if (TryResearch(command.Value, catalogs, out C3Research? research))
                {
                    planPrice.AddRange(research.Costs);
                    (underway, progress) = ResearchUnderway(replica, research);
                    // Each start this client sent is paid already, and a host
                    // that just finished stays under way until its completion
                    // counts.
                    if (OwnPlans)
                    {
                        underway += Predictions?.ResearchStarts(research.Id) ?? 0;
                        if (upgradeFinishing.TryGetValue(research.Id, out List<double>? finishing)) underway += finishing.Count;
                    }
                    string sid = research.Id.ResearchSid.ToString();
                    icon = IconCatalog.ResolveResearchIcon(sid);
                    C3UI.Controls.C3TooltipName name = localization?.ResearchTitle(research) ?? new C3UI.Controls.C3TooltipName(sid);
                    title = name.ToString();
                    available = replica.Player.Research(research).Availability != C3ResearchAvailability.Locked &&
                        C3EconomyRules.Prerequisites(replica.Player, catalogs.Research, research.Prerequisites) ==
                        C3EconomyBlockReason.None && planOwned.Any(host => catalogs.Research.Menu(host).Contains(research.Id)) &&
                        // A building's own upgrade needs a host at the level
                        // before it, as its cell does.
                        (research.Scope != C3ResearchScope.Host || research.Effect is C3ResearchEffect.BuildGate ||
                         HostsAtLevel(replica, catalogs, research, research.Level - 2) >
                         HostsAtLevel(replica, catalogs, research, research.Level - 1));
                    badge = UpgradeBadge(research);
                    tooltip = UnitControlTooltips.Production(Text, name, research.Costs, stock, string.Empty,
                        localization?.TooltipDescription(sid) ?? string.Empty,
                        UnitControlTooltips.Requirements(Text, research.Prerequisites, replica.Player, catalogs.Research, localization));
                }
            }
            else if (TryObject(command.Value, out C3NationUnitId id))
            {
                C3EconomyRules.CurrentPrice(replica.Player, catalogs, id, planPrice);
                bool building = command.Kind == UnitControlCommandKind.Build;
                if (building && planBuildings.TryGetValue(id, out var sites)) (underway, progress) = (sites.Sites, sites.Progress);
                else if (!building && planOrders.TryGetValue(id, out var orders)) (underway, progress) = (orders.Queued, orders.Progress);
                string sid = id.ObjectSid.ToString();
                // As the unit control's cells draw them.
                icon = building ? IconCatalog.ResolveObjectIcon(sid, isBuilding: true) : "hud-material://icons.unit." + sid;
                title = localization?.UnitName(sid) ?? sid;
                tooltip = ObjectTooltip(id, building, title, replica.Player, catalogs, stock, out C3EconomyBlockReason reason);
                // A limit reached is no lack of a requirement: the unit control
                // keeps such a cell bright.
                available = reason is not (C3EconomyBlockReason.Disabled or C3EconomyBlockReason.MissingBuilding or
                    C3EconomyBlockReason.MissingResearch) && (building
                    ? planOwned.Any(builder => catalogs.Construction.TryGetMenu(builder, out var menu) &&
                        menu.Any(slot => slot.Definition.Id.Equals(id)))
                    : planOwned.Any(producer => catalogs.Production.TryGetMenu(producer, out var options) &&
                        options.Any(option => option.Product.Equals(id))));
            }
            // Several items of one thing share its work under way, in order.
            var key = (command.Kind, command.Value);
            int left = underwayLeft.TryGetValue(key, out int unclaimed) ? unclaimed : underway;
            underway = pinned ? left : Math.Min(left, count);
            underwayLeft[key] = left - underway;
            if (underway == 0) progress = null;
            // The resource's disc, as the world's deposit icons draw it.
            var missing = new List<C3HudPlanShortfall>();
            // An ∞ item lacks for the next one only, whatever is under way.
            foreach (var (kind, amount) in C3PlanQueue.Missing(planPrice, pinned ? 1 : count,
                         pinned ? 0 : underway, C3StatisticsReport.ResourceOrder(Text),
                         stock.Available))
                missing.Add(new C3HudPlanShortfall("hud-material://hud.res." + ((int)kind + 1), amount));
            bool countable = Plans.CountableWhen(command);
            string countText = pinned ? "∞" : countable && count > 0 ? CountText(count) : string.Empty;
            // A followed player's queue takes no clicks.
            bool ready = OwnPlans && available && PlanReady(command, replica, catalogs, stock);
            return new C3HudPlanItem(icon, title, countText, pinned, progress, missing,
                tooltip, available, badge, ready);
        }

        // How many of the item the player has made: its completed objects, or
        // one for a completed research; false for what it cannot tell.
        // A building's own upgrade counts the side's living hosts of it that
        // reached its level.
        private bool TryMade(UnitControlCommand command, C3LocalEconomyState replica, C3WorldCatalogs catalogs,
            out int made)
        {
            made = 0;
            C3PlayerEconomyState economy = replica.Player;
            if (command.Kind == UnitControlCommandKind.Research)
            {
                if (!TryResearch(command.Value, catalogs, out C3Research? research)) return false;
                if (!PerHost(research))
                {
                    made = economy.Research(research).Availability == C3ResearchAvailability.Completed ? 1 : 0;
                    return true;
                }
                // Completions as they happen: a host lost later, or a wall
                // piece its gate replaced, still made one.
                made = Completions(research.Id);
                return true;
            }
            if (!TryObject(command.Value, out C3NationUnitId id)) return false;
            made = economy.Count(id).Completed;
            return true;
        }

        // A building's own upgrade, a gate included: made once per host.
        private static bool PerHost(C3Research research) =>
            research.Scope == C3ResearchScope.Host || research.Effect is C3ResearchEffect.BuildGate;

        // How many times the commanded country completed a research, from its
        // statistics.
        private int Completions(C3ResearchId research)
        {
            if (C3ClientReplicationReceiveSystem.StatisticsOf(EntityManager) is not { } statistics ||
                !statistics.Players.TryGetValue(LocalPlayer.PrimarySlot.Value, out C3PlayerStatistics? player)) return 0;
            int completions = 0;
            foreach (C3StatisticsUpgrade upgrade in player.Upgrades)
                if (upgrade.Research.Equals(research)) completions++;
            return completions;
        }

        // Follows each planned per-host upgrade between refreshes (see the
        // fields above).
        private void TrackUpgrades(C3LocalEconomyState replica, C3WorldCatalogs catalogs)
        {
            double tick = SystemAPI.TryGetSingleton(out C3ReplicaClock clock) ? clock.EstimatedServerTick : 0;
            foreach (UnitControlCommand command in Plans.Items.Select(item => item.Command).Distinct())
            {
                if (command.Kind != UnitControlCommandKind.Research || !TryResearch(command.Value, catalogs, out C3Research? research) ||
                    !PerHost(research)) continue;
                C3ResearchId id = research.Id;
                if (!upgradeFinishing.TryGetValue(id, out List<double>? finishing)) upgradeFinishing[id] = finishing = new();
                if (!upgradeEarly.TryGetValue(id, out List<double>? early)) upgradeEarly[id] = early = new();
                int completions = Completions(id);
                int completed = upgradeCompletions.TryGetValue(id, out int seen) ? Math.Max(0, completions - seen) : 0;
                upgradeCompletions[id] = completions;
                int matched = Math.Min(completed, finishing.Count);
                finishing.RemoveRange(0, matched);
                for (int extra = matched; extra < completed; extra++) early.Add(tick);
                finishing.RemoveAll(stopped => tick - stopped > FinishingHoldTicks);
                early.RemoveAll(arrived => tick - arrived > FinishingHoldTicks);
                var running = new HashSet<ulong>();
                foreach (var (hostId, state) in replica.Hosts)
                    if (state.IsWorking && Running(state).Equals(id)) running.Add(hostId);
                if (upgradeRunning.TryGetValue(id, out HashSet<ulong>? before))
                    foreach (ulong host in before)
                    {
                        if (running.Contains(host)) continue;
                        if (early.Count > 0) early.RemoveAt(0);
                        else finishing.Add(tick);
                    }
                upgradeRunning[id] = running;
            }
        }

        private static bool TryObject(string value, out C3NationUnitId id)
        {
            int slash = value.IndexOf('/');
            id = slash > 0 && slash < value.Length - 1 ? new C3NationUnitId(value[..slash], value[(slash + 1)..]) : default;
            return id.IsValid;
        }

        private static bool TryResearch(string value, C3WorldCatalogs catalogs,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out C3Research? research)
        {
            research = null;
            int slash = value.IndexOf('/');
            return slash > 0 && slash < value.Length - 1 &&
                catalogs.Research.TryGet(new C3ResearchId(value[..slash], value[(slash + 1)..]), out research);
        }

        // Whether the queue shown is this client's own, whose unsettled orders
        // it predicts.
        private bool OwnPlans => followedPlans == null;

        // The side's orders of the planned products and its unfinished sites,
        // in one pass each. The viewer's own count what it sent and the server
        // has not shown yet: their price is spent already.
        private void GatherUnderway(PlayerSlotId owner, IEnumerable<UnitControlCommand> planned)
        {
            underwayLeft.Clear();
            planOwned.Clear();
            if (C3ClientReplicationReceiveSystem.EconomyOf(EntityManager, owner.Value) is { } economy)
                foreach (var (kind, counts) in economy.Player.ObjectCounts)
                    if (counts.Completed > 0) planOwned.Add(kind);
            planOrders.Clear();
            planBuildings.Clear();
            plannedProducts.Clear();
            foreach (UnitControlCommand command in planned)
                if (command.Kind == UnitControlCommandKind.Produce && TryObject(command.Value, out C3NationUnitId product))
                    plannedProducts.Add(product);
            if (plannedProducts.Count > 0)
            {
                using NativeArray<Entity> producers = planProducers.ToEntityArray(Allocator.Temp);
                foreach (Entity producer in producers)
                {
                    if (EntityManager.GetComponentData<WorldEntityOwner>(producer).SlotId != owner) continue;
                    foreach (C3NationUnitId product in plannedProducts)
                    {
                        // The owner's view, its predicted orders included.
                        C3QueuedProduct queued = Queued(producer, product);
                        if (queued.Count == 0 && !queued.IsActive) continue;
                        planOrders.TryGetValue(product, out var orders);
                        planOrders[product] = (orders.Queued + queued.Count,
                            queued.IsActive ? Math.Max(orders.Progress ?? 0, queued.ProgressRatio) : orders.Progress);
                    }
                }
            }
            C3CommandPredictionSystem? predictions = OwnPlans ? Predictions : null;
            using NativeArray<Entity> sites = planSites.ToEntityArray(Allocator.Temp);
            using NativeArray<C3ConstructionSite> states = planSites.ToComponentDataArray<C3ConstructionSite>(Allocator.Temp);
            using NativeArray<WorldEntityOwner> owners = planSites.ToComponentDataArray<WorldEntityOwner>(Allocator.Temp);
            planSiteSpots.Clear();
            for (int index = 0; index < sites.Length; index++)
            {
                if (owners[index].SlotId != owner || states[index].Status != C3ConstructionStatus.Unfinished) continue;
                C3NationUnitId building = C3WorldCatalogAccess.IdOf(EntityManager, sites[index]);
                planBuildings.TryGetValue(building, out var known);
                planBuildings[building] = (known.Sites + 1, Math.Max(known.Progress, states[index].Progress));
                if (predictions != null)
                    planSiteSpots.Add((building, EntityManager.GetComponentData<Unity.Transforms.LocalTransform>(sites[index]).Position.xz));
            }
            if (predictions == null) return;
            // A predicted site gives way only once the server's is drawn at
            // its very place, and lingers to the horizon when the server laid
            // it a little aside: a real site of the building where it stands
            // is the one it stands for, and counts already.
            using NativeArray<C3PredictedSite> predicted = planPredictedSites.ToComponentDataArray<C3PredictedSite>(Allocator.Temp);
            using NativeArray<Unity.Transforms.LocalTransform> poses =
                planPredictedSites.ToComponentDataArray<Unity.Transforms.LocalTransform>(Allocator.Temp);
            for (int index = 0; index < predicted.Length; index++)
            {
                C3NationUnitId building = predicted[index].Building;
                Unity.Mathematics.float2 at = poses[index].Position.xz;
                if (planSiteSpots.Exists(spot => spot.Building.Equals(building) &&
                        Unity.Mathematics.math.distancesq(spot.At, at) < SameSiteDistance * SameSiteDistance)) continue;
                planBuildings.TryGetValue(building, out var known);
                planBuildings[building] = (known.Sites + 1, known.Progress);
            }
        }

        // The portrait of the one kind of unit an upgrade changes, as the unit
        // control draws it; none for an upgrade of several kinds or of none.
        internal static string UpgradeBadge(C3Research research)
        {
            IReadOnlyList<C3NationUnitId>? targets = research.Effect switch
            {
                C3ResearchEffect.LifePercent life => life.TargetDefinitions,
                C3ResearchEffect.Shield shield => shield.TargetDefinitions,
                C3ResearchEffect.Healing healing => healing.TargetDefinitions,
                C3ResearchEffect.DefinitionStats stats => stats.TargetDefinitions,
                _ => null
            };
            if (targets == null || targets.Count == 0) return string.Empty;
            string sid = targets[0].ObjectSid.ToString();
            foreach (C3NationUnitId target in targets)
                if (target.ObjectSid.ToString() != sid) return string.Empty;
            return "hud-material://icons.unit." + sid;
        }

        // The unit control cell's tooltip for a unit or a building.
        private C3UI.Controls.C3TooltipContent ObjectTooltip(C3NationUnitId id, bool building, string title,
            C3PlayerEconomyState economy, C3WorldCatalogs catalogs, C3PlayerResourceLedger stock, out C3EconomyBlockReason reason)
        {
            string sid = id.ObjectSid.ToString();
            catalogs.NationUnits.TryGet(id, out C3NationUnit? definition);
            string lockId = string.Empty;
            int lockCount = 0;
            string time = string.Empty;
            if (building && catalogs.Construction.TryGetDefinition(id, out C3ConstructionDefinition? construction))
            {
                (lockId, lockCount) = (construction.UnitLockId, construction.UnitLockCount);
                time = UnitControlTooltips.BuildingTime(construction.DurationSeconds * BuildTimeFactor(economy, id), catalogs.Rules);
            }
            else if (!building && ProductOption(id, catalogs) is { } option)
            {
                (lockId, lockCount) = (option.UnitLockId, option.UnitLockCount);
                time = UnitControlTooltips.UnitTime(option.DurationSeconds * BuildTimeFactor(economy, id));
            }
            reason = C3EconomyRules.ObjectAccess(economy, catalogs, id, lockId, lockCount);
            IReadOnlyList<C3Research>? unlockers = reason == C3EconomyBlockReason.Disabled
                ? C3EconomyRules.ObjectUnlockers(economy, catalogs, id) : null;
            string description = localization?.TooltipDescription(sid, definition?.Definition.FarmCapacity ?? 0) ?? string.Empty;
            return UnitControlTooltips.Production(Text, new C3UI.Controls.C3TooltipName(title),
                C3EconomyRules.CurrentPrice(economy, catalogs, id), stock, time, description,
                UnitControlTooltips.Requirements(Text, catalogs.Economy.Get(id).Prerequisites, economy, catalogs.Research, localization, unlockers),
                RootError(reason) ?? LimitError(reason, economy, id, lockId, lockCount, definition?.Definition.ArtilleryIndex ?? -1));
        }

        private C3ProductionOption? ProductOption(C3NationUnitId product, C3WorldCatalogs catalogs)
        {
            if (productOptions == null)
            {
                productOptions = new Dictionary<C3NationUnitId, C3ProductionOption>();
                for (int index = 0; index < catalogs.NationUnits.Count; index++)
                    if (catalogs.Production.TryGetMenu(catalogs.NationUnits.DefinitionAt(index).Id, out var menu))
                        foreach (C3ProductionOption option in menu)
                            productOptions.TryAdd(option.Product, option);
            }
            return productOptions.TryGetValue(product, out C3ProductionOption? found) ? found : null;
        }

        // How many hosts research it now and the furthest of them: one for the
        // side's research, every host running a building's own upgrade.
        private (int Hosts, float? Progress) ResearchUnderway(C3LocalEconomyState replica, C3Research research)
        {
            double tick = SystemAPI.TryGetSingleton(out C3ReplicaClock clock) ? clock.EstimatedServerTick : 0;
            float? Progress(C3ResearchHostState state) => state.FinishTick <= state.StartedTick ? null :
                UnityEngine.Mathf.Clamp01((float)((tick - state.StartedTick) / (state.FinishTick - state.StartedTick)));
            if (!PerHost(research))
            {
                ulong host = replica.Player.Research(research).HostId;
                return host != 0 && replica.Hosts.TryGetValue(host, out C3ResearchHostState running) &&
                    Progress(running) is { } progress ? (1, progress) : (0, null);
            }
            int hosts = 0;
            float? furthest = null;
            foreach (var (_, state) in replica.Hosts)
            {
                if (!state.IsWorking || !Running(state).Equals(research.Id)) continue;
                hosts++;
                if (Progress(state) is { } progress) furthest = Math.Max(furthest ?? 0, progress);
            }
            return (hosts, furthest);
        }

        // How many of the side's living hosts of a building's own upgrade have
        // reached a level: every one for level none.
        private int HostsAtLevel(C3LocalEconomyState replica, C3WorldCatalogs catalogs, C3Research research, int level)
        {
            int hosts = 0;
            if (level <= 0)
            {
                foreach (var (kind, counts) in replica.Player.ObjectCounts)
                    if (catalogs.Research.Menu(kind).Contains(research.Id)) hosts += counts.Completed;
                return hosts;
            }
            foreach (var (hostId, state) in replica.Hosts)
                if (state.IndividualLevel >= level && LivingHost(hostId, catalogs, research.Id)) hosts++;
            return hosts;
        }

        // A host of the side, still standing, whose menu has the research.
        private bool LivingHost(ulong hostId, C3WorldCatalogs catalogs, C3ResearchId research) =>
            World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>() is { } replication &&
            replication.TryGetReplicaEntity(hostId, out Entity host) && EntityManager.Exists(host) && Alive(host) &&
            Hosts(catalogs.Research, host, research);
    }
}
