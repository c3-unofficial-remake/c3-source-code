// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;
using C3Navigation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using C3World;

namespace C3Replication
{
    // A construction site this client shows from the click until the
    // server's own site is drawn in its place. It is a local replica: it
    // renders and blocks placement like a site, but nothing can select or
    // command it, and it lends no sight.
    public struct C3PredictedSite : IComponentData
    {
        // What it builds: the plan queue counts it as under way.
        public C3NationUnitId Building;
    }

    // One product of a producer's queue as its owner should see it.
    public struct C3QueuedProduct
    {
        public C3NationUnitId Product;
        public int Count;
        // The amount of the product's last finite order, which a repeat
        // order converts.
        public int LastOrder;
        public bool Repeat;
        public bool IsActive;
        public float ProgressRatio;
    }

    // The client's immediate answer to its own economy commands: a site, a
    // queue entry, a research in progress, a market trade's move of the
    // shared rates, a rally point, and the resources they spend, refund or buy. The server settles each with the command's one economy reply
    // (C3EconomyCommandResult):
    // - a failure drops the prediction at once; the reply's notification
    //   says why;
    // - a success keeps it until replicated state as of the reply tick
    //   includes the command: resources and economy state by their server
    //   ticks, a producer's queue by its frame tick, the market rates by
    //   their tick, a site until the server's site is drawn, a rally point
    //   until the replica holds the same point. A success that changed nothing replicates
    //   nothing, so every part also ends once the view is a horizon past the
    //   reply tick, the wait the client allows any spawn
    //   (C3ClientReplicationReceiveSystem).
    // Commands and replies travel reliable and ordered and every economy
    // command gets a reply, so a prediction waits only for its round trip; one
    // still unsettled after UnsettledSeconds is dropped as refused. A dropped
    // connection disposes the client world and every prediction with it.
    // Predictions are local and never change authority state.
    [WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(C3ClientReplicationPlaybackSystem))]
    public partial class C3CommandPredictionSystem : SystemBase
    {
        // The server's stamp priority for a non-wall site (C3ConstructionSites).
        private const int SiteObstaclePriority = 80;
        private const double UnsettledSeconds = 10d;

        // Predicted sites count down from the top of the id range, the
        // server allocates upward from 1; replicated ids above the floor are
        // refused (C3ClientReplicaStateApplier).
        public const ulong PredictedIdFloor = long.MaxValue - uint.MaxValue;

        private enum ProductionOperation : byte
        {
            None,
            Enqueue,
            EnqueueRepeat,
            Cancel,
            CancelRepeat
        }

        private sealed class Prediction
        {
            public ulong RequestId;
            public double IssuedAt;
            public C3PlayerResourceLedger Spent;
            public C3PlayerResourceLedger Refund;
            public bool CostReleased;
            public bool Settled;
            public ulong Tick;
            public readonly List<Entity> Sites = new();
            public WorldEntityId Producer;
            public C3NationUnitId Product;
            public ProductionOperation Operation;
            public int Amount;
            public WorldEntityId Host;
            public C3ResearchId Research;
            public ulong ResearchStartedTick;
            public ulong ResearchFinishTick;
            public bool HasResearch;
            public C3ResourceKind Sell;
            public C3ResourceKind Buy;
            public int Sold;
            public int Bought;
            public bool HasTrade;
            // Planned sites (C3ConstructionTargetKind.Sites).
            public bool Batch;
            public WorldEntityId RallyHost;
            public float2 RallyPoint;

            public bool IsDone => CostReleased && Sites.Count == 0 && !Producer.IsValid && !HasResearch && !HasTrade &&
                !RallyHost.IsValid;
        }

        private sealed class QueueView
        {
            public int Version = -1;
            public ulong Tick;
            public readonly List<C3QueuedProduct> Products = new();
        }

        private readonly List<Prediction> predictions = new();
        private readonly List<C3ResourceCost> price = new(6);
        private readonly List<int> wallSprites = new();
        private readonly List<int2> wallCells = new();
        private readonly HashSet<int2> spawnedCells = new();
        private readonly Dictionary<Entity, QueueView> queueViews = new();
        private readonly List<Entity> deadQueueViews = new();
        private EntityQuery realSites;
        private EntityQuery resourceStates;
        private EntityQuery marketStates;
        private ulong nextPredictedId = long.MaxValue;

        // Whether a replica is drawn yet. Presentation installs the real
        // check; a headless client has no drawing to wait for.
        public Func<Entity, bool> IsPresented { get; set; } = static _ => true;

        // Resources spent by unsettled commands, not yet in the replicated
        // ledger.
        public C3PlayerResourceLedger Reserved { get; private set; }

        // Resources unsettled cancels return and unsettled trades buy, not yet
        // in the replicated ledger.
        public C3PlayerResourceLedger Refunding { get; private set; }

        public int Version { get; private set; }

        // A squad this client asked to form (C3SquadRecruitment, of the very
        // members it names) or to disband. The members' replicas show the
        // predicted membership from the click, so the panel, the formation
        // list and the selection treat them as the squad, or as loose troops,
        // at once. The server's answer to the command's own request id is the
        // truth: it names the squad formed and its members, or the members a
        // disband set loose, or a refusal. From the answer the members show
        // that truth until their own combat records agree with it, since a
        // record sent before the command ran can still be on its way. With
        // no answer after UnsettledSeconds the members show what the server
        // last said of them.
        private sealed class SquadPrediction
        {
            public ulong RequestId;
            public bool Disband;
            public Entity[] Members = Array.Empty<Entity>();
            public C3SquadRuntime[] Predicted = Array.Empty<C3SquadRuntime>();
            // What the server last said of each member, and its combat
            // revision then.
            public C3SquadRuntime[] Server = Array.Empty<C3SquadRuntime>();
            public uint[] Revisions = Array.Empty<uint>();
            // Members a later prediction took over: this one no longer
            // speaks for them.
            public bool[] Left = Array.Empty<bool>();
            public Moment Issued;
            // Set by the answer (or the timeout): what each member shows,
            // and whether its records agree yet.
            public bool Answered;
            public Moment AnsweredAt;
            public C3SquadRuntime[] Target = Array.Empty<C3SquadRuntime>();
            public bool[] Agreed = Array.Empty<bool>();
            public bool Superseded;
            // A disband across several controlled countries is scheduled,
            // and answered, once per country under one request id.
            public int Parts = 1;
            public int Named = 1;
            public readonly HashSet<Entity> Taken = new();
            public bool AnyTaken;
        }

        // How a predicted squad command ended. Result holds the server's
        // members: the squad formed, or the members a disband set loose; it
        // is null for a refusal or an answer that never came. Superseded: a
        // later click took over every member first.
        public readonly struct C3SquadOutcome
        {
            public C3SquadOutcome(Entity[] members, Entity[]? result, bool superseded = false)
            {
                Members = members;
                Result = result;
                Superseded = superseded;
            }

            public Entity[] Members { get; }
            public Entity[]? Result { get; }
            public bool Superseded { get; }
        }

        // How long an answered member shows the answer over records that
        // disagree: records sent before the command ran.
        private const double AgreeSeconds = 2d;

        // A squad command applies in pause, where the world's clock stands
        // still: its prediction ages by whichever clock ran further, real
        // time in pause, the world's when frames outrun it.
        private readonly struct Moment
        {
            public Moment(double world, double real)
            {
                World = world;
                Real = real;
            }

            public double World { get; }
            public double Real { get; }
        }

        private Moment Now => new(World.Time.ElapsedTime, UnityEngine.Time.realtimeSinceStartupAsDouble);

        private double Since(Moment then)
        {
            Moment now = Now;
            return Math.Max(now.World - then.World, now.Real - then.Real);
        }

        private readonly List<SquadPrediction> squads = new();
        // Each member's newest prediction: a click on troops another click
        // still predicts takes them over.
        private readonly Dictionary<Entity, SquadPrediction> claims = new();
        private readonly Queue<C3SquadOutcome> squadOutcomes = new();
        private EntityQuery squadReplicas;

        // A troop a create still waits for the server to answer for.
        public bool IsRecruiting(Entity entity) =>
            claims.TryGetValue(entity, out SquadPrediction squad) && !squad.Disband && !squad.Answered;

        public bool HasSquadPredictions => squads.Count != 0;

        // Counts restarts that dropped every predicted squad unanswered.
        public int SquadsDropped { get; private set; }

        // The members the click recruited and sent (troops, then the officer
        // and drummer when the formation takes leaders) join a predicted
        // squad of the formation at once. The outcome hands back this
        // members array itself, so the caller can pair it with what it kept
        // for the click.
        public void PredictSquad(ulong requestId, WorldEntityId officer, Entity[] members, int formationId)
        {
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
            catalogs.Formations.TryGet(formationId, out C3Formation formation);
            Entity leader = members[0];
            foreach (Entity member in members)
                if (EntityManager.GetComponentData<WorldEntityIdentity>(member).Id == officer)
                    leader = member;
            LocalTransform pose = EntityManager.GetComponentData<LocalTransform>(leader);
            float2 facing = math.normalizesafe(math.mul(pose.Rotation, new float3(0, 0, 1)).xz, new float2(0, 1));
            uint owner = EntityManager.GetComponentData<WorldEntityOwner>(leader).SlotId.Value;
            if (nextPredictedId <= PredictedIdFloor)
                throw new InvalidOperationException("The predicted id range is exhausted.");
            ulong squadId = nextPredictedId--;
            int roster = NextRosterIndex(owner);
            var predicted = new C3SquadRuntime[members.Length];
            for (int index = 0; index < members.Length; index++)
                predicted[index] = new C3SquadRuntime
                {
                    SquadId = squadId, FormationDefinitionId = formationId, SlotIndex = index,
                    SlotPosition = EntityManager.GetComponentData<LocalTransform>(members[index]).Position.xz,
                    Facing = facing, GroupCenter = pose.Position.xz, GroupFacing = facing,
                    ShieldBonus = formation.ShieldBonus, DamageBonus = formation.DamageBonus, RosterIndex = roster,
                    GridWidth = formation.Width, GridHeight = formation.Height, OwnerSlot = owner
                };
            Add(new SquadPrediction { RequestId = requestId, Members = members, Predicted = predicted });
        }

        // The squads' members are loose troops at once, as the original
        // gives them back to the selection when it disbands.
        // Named: the units the command names, whose owners each answer.
        public void PredictDisband(ulong requestId, Entity[] members, IReadOnlyList<Entity> named)
        {
            if (members.Length == 0) return;
            var owners = new HashSet<uint>();
            foreach (Entity unit in named)
                if (EntityManager.HasComponent<WorldEntityOwner>(unit))
                    owners.Add(EntityManager.GetComponentData<WorldEntityOwner>(unit).SlotId.Value);
            Add(new SquadPrediction
            {
                RequestId = requestId, Disband = true, Members = members,
                Predicted = new C3SquadRuntime[members.Length], Parts = Math.Max(1, owners.Count),
                Named = named.Count
            });
        }

        private void Add(SquadPrediction squad)
        {
            int count = squad.Members.Length;
            squad.Issued = Now;
            squad.Server = new C3SquadRuntime[count];
            squad.Revisions = new uint[count];
            squad.Left = new bool[count];
            squad.Target = new C3SquadRuntime[count];
            squad.Agreed = new bool[count];
            for (int index = 0; index < count; index++)
            {
                Entity member = squad.Members[index];
                // A troop an earlier click still predicts keeps what the
                // server last said of it, never that click's prediction.
                if (claims.TryGetValue(member, out SquadPrediction older) &&
                    Array.IndexOf(older.Members, member) is var previous and >= 0)
                {
                    squad.Server[index] = older.Server[previous];
                    squad.Revisions[index] = older.Revisions[previous];
                    older.Left[previous] = true;
                }
                else
                {
                    squad.Server[index] = EntityManager.GetComponentData<C3SquadRuntime>(member);
                    squad.Revisions[index] = Revision(member);
                }
                claims[member] = squad;
                EntityManager.SetComponentData(member, squad.Predicted[index]);
            }
            squads.Add(squad);
            Changed();
        }

        // The next roster number after the owner's squads on the replicas,
        // predicted ones included.
        private int NextRosterIndex(uint owner)
        {
            using NativeArray<C3SquadRuntime> runtimes = squadReplicas.ToComponentDataArray<C3SquadRuntime>(Allocator.Temp);
            int next = 0;
            foreach (C3SquadRuntime runtime in runtimes)
                if (runtime.SquadId != 0 && runtime.OwnerSlot == owner)
                    next = math.max(next, runtime.RosterIndex + 1);
            return next;
        }

        private uint Revision(Entity member) => EntityManager.HasComponent<C3ReplicaCombat>(member)
            ? EntityManager.GetComponentData<C3ReplicaCombat>(member).Revision.Value : 0;

        // The server's answer to one of this client's squad commands, by the
        // command's request id: the squad formed and its members, the members
        // a disband set loose, or a refusal.
        internal void SquadAnswered(ulong requestId, C3SquadCreationResult result, ulong squadId,
            IReadOnlyList<Entity> members)
        {
            SquadPrediction? squad = squads.Find(candidate => candidate.RequestId == requestId);
            if (squad == null || squad.Answered) return;
            bool taken = result is C3SquadCreationResult.Created or C3SquadCreationResult.CreatedFilled or
                C3SquadCreationResult.Disbanded;
            if (taken)
            {
                squad.AnyTaken = true;
                foreach (Entity member in members) squad.Taken.Add(member);
            }
            if (--squad.Parts > 0) return;
            Finish(squad, squadId);
        }

        // The server turned the command away before it ran: all of it, or,
        // for a disband, every unit it named.
        internal void SquadRejected(ulong requestId, C3CommandRejectReason reason, int rejected)
        {
            SquadPrediction? squad = squads.Find(candidate => candidate.RequestId == requestId);
            if (squad == null || squad.Answered) return;
            bool partial = squad.Disband && rejected < squad.Named && reason is C3CommandRejectReason.NotControlled or
                C3CommandRejectReason.UnknownEntity or C3CommandRejectReason.Ineligible;
            if (partial) return;
            squad.Parts = 0;
            Finish(squad, 0);
        }

        // Every answer is in: the members show the server's result, and the
        // selection may follow it.
        private void Finish(SquadPrediction squad, ulong squadId)
        {
            for (int index = 0; index < squad.Members.Length; index++)
            {
                if (squad.Left[index]) continue;
                Entity member = squad.Members[index];
                bool named = squad.Taken.Contains(member);
                C3SquadRuntime target = squad.Server[index];
                if (named)
                {
                    target = squad.Disband ? default : squad.Predicted[index];
                    if (!squad.Disband) target.SquadId = squadId;
                }
                squad.Target[index] = target;
            }
            // A troop the server chose in place of a sent one shows in the
            // squad too, until its own record says so.
            if (squad.AnyTaken && !squad.Disband && squad.Members.Length > 0)
            {
                C3SquadRuntime template = squad.Predicted[0];
                template.SquadId = squadId;
                foreach (Entity member in squad.Taken)
                    if (Alive(member) && Array.IndexOf(squad.Members, member) < 0)
                    {
                        template.SlotIndex = squad.Members.Length;
                        EntityManager.SetComponentData(member, template);
                    }
            }
            Answer(squad);
            Entity[]? truth = squad.AnyTaken ? Living(new List<Entity>(squad.Taken)) : null;
            squadOutcomes.Enqueue(new C3SquadOutcome(squad.Members, truth, squad.Superseded));
            Changed();
        }

        // The members from here show the answer (or, timed out, the server's
        // last word) until their records agree.
        private void Answer(SquadPrediction squad)
        {
            squad.Answered = true;
            squad.AnsweredAt = Now;
            for (int index = 0; index < squad.Members.Length; index++)
            {
                if (Settled(squad, index)) continue;
                squad.Agreed[index] = squad.Target[index].SquadId == squad.Server[index].SquadId;
                EntityManager.SetComponentData(squad.Members[index], squad.Target[index]);
            }
        }

        public bool TryTakeSquadOutcome(out C3SquadOutcome outcome) => squadOutcomes.TryDequeue(out outcome);

        // A paused match runs no client simulation, so the command panel
        // settles predicted squads each frame too; settling twice in a frame
        // changes nothing.
        public void SettleSquads()
        {
            if (squads.Count == 0) return;
            bool changed = false;
            for (int index = squads.Count - 1; index >= 0; index--)
            {
                SquadPrediction squad = squads[index];
                if (!squad.Superseded && Array.TrueForAll(squad.Left, left => left))
                {
                    // Later clicks took over every member: this command's
                    // answer still comes, and pairs by its request id.
                    squad.Superseded = true;
                    if (!squad.Answered) squadOutcomes.Enqueue(new C3SquadOutcome(squad.Members, null, superseded: true));
                }
                Listen(squad);
                if (!squad.Answered)
                {
                    if (Since(squad.Issued) <= UnsettledSeconds)
                    {
                        if (!squad.Superseded) Hold(squad, squad.Predicted);
                        continue;
                    }
                    // No answer came: the server's last word stands.
                    for (int member = 0; member < squad.Members.Length; member++)
                        squad.Target[member] = squad.Server[member];
                    Answer(squad);
                    if (!squad.Superseded) squadOutcomes.Enqueue(new C3SquadOutcome(squad.Members, null));
                    changed = true;
                }
                bool agreed = true;
                for (int member = 0; member < squad.Members.Length; member++)
                    agreed &= squad.Agreed[member] || Settled(squad, member);
                if (!agreed && Since(squad.AnsweredAt) <= AgreeSeconds)
                {
                    Hold(squad, squad.Target);
                    continue;
                }
                Remove(index);
                changed = true;
            }
            if (changed) Changed();
        }

        private void Remove(int index)
        {
            SquadPrediction squad = squads[index];
            squads.RemoveAt(index);
            foreach (Entity member in squad.Members)
                if (claims.TryGetValue(member, out SquadPrediction claim) && claim == squad)
                    claims.Remove(member);
        }

        // A member gone, dead, or taken over by a later click.
        private bool Settled(SquadPrediction squad, int index) => squad.Left[index] || !Alive(squad.Members[index]);

        // Notes each member's combat records since the click. Once answered,
        // a record agrees when it names the answer's squad (or none).
        private void Listen(SquadPrediction squad)
        {
            for (int index = 0; index < squad.Members.Length; index++)
            {
                Entity member = squad.Members[index];
                if (Settled(squad, index)) continue;
                uint revision = Revision(member);
                if (revision == squad.Revisions[index]) continue;
                squad.Revisions[index] = revision;
                C3SquadRuntime said = EntityManager.GetComponentData<C3SquadRuntime>(member);
                squad.Server[index] = said;
                if (squad.Answered) squad.Agreed[index] |= said.SquadId == squad.Target[index].SquadId;
            }
        }

        // The members not settled show what this prediction holds.
        private void Hold(SquadPrediction squad, C3SquadRuntime[] shown)
        {
            for (int index = 0; index < squad.Members.Length; index++)
            {
                if (Settled(squad, index) || squad.Answered && squad.Agreed[index]) continue;
                Entity member = squad.Members[index];
                if (EntityManager.GetComponentData<C3SquadRuntime>(member).SquadId != shown[index].SquadId)
                    EntityManager.SetComponentData(member, shown[index]);
            }
        }

        private bool Alive(Entity member) => EntityManager.Exists(member) &&
            EntityManager.HasComponent<C3SquadRuntime>(member) &&
            (!EntityManager.HasComponent<C3LifeState>(member) || EntityManager.GetComponentData<C3LifeState>(member).IsAlive);

        private Entity[] Living(IReadOnlyList<Entity> members)
        {
            var living = new List<Entity>(members.Count);
            foreach (Entity member in members)
                if (Alive(member)) living.Add(member);
            return living.ToArray();
        }

        protected override void OnCreate()
        {
            realSites = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3ConstructionSite, WorldEntityOwner, LocalTransform>()
                .WithNone<C3PredictedSite>()
                .Build(this);
            resourceStates = GetEntityQuery(ComponentType.ReadOnly<C3LocalPlayerResourceState>());
            marketStates = GetEntityQuery(ComponentType.ReadOnly<C3MarketRates>(),
                ComponentType.ReadOnly<C3MarketReplicaState>());
            squadReplicas = GetEntityQuery(ComponentType.ReadOnly<C3SquadRuntime>());
        }

        // The resources the server will hold once the unsettled commands run.
        public C3PlayerResourceLedger Available(in C3LocalPlayerResourceState state) => new()
        {
            Food = state.Food - Reserved.Food + Refunding.Food,
            Wood = state.Wood - Reserved.Wood + Refunding.Wood,
            Stone = state.Stone - Reserved.Stone + Refunding.Stone,
            Gold = state.Gold - Reserved.Gold + Refunding.Gold,
            Iron = state.Iron - Reserved.Iron + Refunding.Iron,
            Coal = state.Coal - Reserved.Coal + Refunding.Coal
        };

        internal void Construction(ulong requestId, PlayerSlotId slot, C3ConstructionDefinition definition,
            C3ConstructionTarget target, IReadOnlyCollection<int2>? predictedWallCells)
        {
            if (target.Kind == C3ConstructionTargetKind.ExistingBuilding) return;
            C3ReplicaBootstrap? bootstrap = World.GetExistingSystemManaged<C3ClientContentStreamingSystem>()
                ?.Bootstrap;
            if (bootstrap == null || !SystemAPI.TryGetSingleton(out C3CombatTerrain terrain) ||
                !SystemAPI.TryGetSingleton(out C3NavigationMap walkways)) return;
            Prediction prediction = Issue(requestId);
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
            if (target.Kind == C3ConstructionTargetKind.WallLine)
            {
                // A wall costs nothing when laid (TryExecuteWall); each cell
                // the server lays becomes a site. The original lays a
                // repeated cell at its last passing index, with that index's
                // sprite (C3ConstructionPlacement.ValidateWallLine).
                wallCells.Clear();
                foreach (int2 cell in target.WallCells) wallCells.Add(C3WallLayout.FromUnityCell(cell));
                C3WallLayout.CreateSprites(wallCells, wallSprites);
                spawnedCells.Clear();
                for (int index = wallCells.Count - 1; index >= 0; index--)
                {
                    if (predictedWallCells != null && !Contains(predictedWallCells, target.WallCells[index]) ||
                        !spawnedCells.Add(wallCells[index])) continue;
                    C3WallPieceDefinition piece = definition.Wall!.Piece(wallSprites[index]);
                    float2 position = C3WallLayout.UnityCenter(wallCells[index]);
                    prediction.Sites.Add(SpawnSite(slot, definition, bootstrap.Catalog.Resolve(piece.ContentKey),
                        piece.Footprint, piece.Priority, position,
                        C3ConstructionPlacement.GroundHeight(ref terrain.Blob.Value, ref walkways.Blob.Value, position)));
                }
            }
            else if (target.Kind == C3ConstructionTargetKind.Sites)
            {
                prediction.Batch = true;
                // Planned sites: the server lays them in order and may stop
                // short; a site it did not lay has no server site to hand
                // over to and goes when the prediction settles.
                foreach (float2 planned in target.Sites)
                {
                    float2 position = C3ConstructionPlacement.SnapGround(planned);
                    prediction.Sites.Add(SpawnSite(slot, definition, bootstrap.Catalog.Resolve(definition.ContentKey),
                        definition.Footprint, SiteObstaclePriority, position,
                        C3ConstructionPlacement.GroundHeight(ref terrain.Blob.Value, ref walkways.Blob.Value, position)));
                }

                if (TryEconomy(out C3PlayerEconomyState? economy))
                {
                    C3EconomyRules.CurrentPrice(economy!, catalogs, definition.Id, price);
                    Add(ref prediction.Spent, price, target.Sites.Count);
                }
            }
            else
            {
                float2 position;
                float height;
                C3ConstructionDefinition site = definition;
                if (target.Kind == C3ConstructionTargetKind.ResourceDeposit)
                {
                    if (!World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>()
                            .TryGetReplicaEntity(target.DepositEntityId.Value, out Entity deposit) ||
                        !EntityManager.HasComponent<C3ResourceDeposit>(deposit))
                    {
                        predictions.Remove(prediction);
                        return;
                    }

                    site = catalogs.Construction.MineVariant(definition.Id.NationSid.ToString(),
                        EntityManager.GetComponentData<C3ResourceDeposit>(deposit).Kind);
                    float3 depositPosition = EntityManager.GetComponentData<LocalTransform>(deposit).Position;
                    position = depositPosition.xz;
                    height = depositPosition.y;
                }
                else
                {
                    position = C3ConstructionPlacement.SnapGround(target.GroundPosition);
                    height = C3ConstructionPlacement.GroundHeight(ref terrain.Blob.Value, ref walkways.Blob.Value, position);
                }

                prediction.Sites.Add(SpawnSite(slot, site, bootstrap.Catalog.Resolve(site.ContentKey),
                    site.Footprint, SiteObstaclePriority, position, height));
                if (TryEconomy(out C3PlayerEconomyState? economy))
                {
                    C3EconomyRules.CurrentPrice(economy!, catalogs, site.Id, price);
                    Add(ref prediction.Spent, price, 1);
                }
            }

            Changed();
        }

        // The server's Enqueue and Cancel (C3ProductionSystem) on the queue
        // this client already shows: what they admit, convert, remove and
        // refund.
        internal void Production(ulong requestId, WorldEntityId producer, C3ProductionCommandKind kind,
            C3NationUnitId product, int amount, float2 rallyPoint = default)
        {
            if (kind == C3ProductionCommandKind.SetRallyPoint)
            {
                Prediction rally = Issue(requestId);
                rally.RallyHost = producer;
                rally.RallyPoint = rallyPoint;
                Changed();
                return;
            }

            if (kind is not (C3ProductionCommandKind.Enqueue or C3ProductionCommandKind.Cancel) ||
                !TryEconomy(out C3PlayerEconomyState? economy) ||
                !TryResources(out C3LocalPlayerResourceState resources, out _)) return;
            // Every producer of a command gets one, as each gets a reply.
            Prediction prediction = Issue(requestId);
            if (!World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>()
                    .TryGetReplicaEntity(producer.Value, out Entity replica)) return;
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
            C3EconomyRules.CurrentPrice(economy!, catalogs, product, price);
            C3QueuedProduct queued = Queued(replica, product);
            bool field = IsField(catalogs, replica, product);
            prediction.Producer = producer;
            prediction.Product = product;
            if (kind == C3ProductionCommandKind.Enqueue && amount == -1)
            {
                if (!queued.Repeat)
                {
                    prediction.Operation = ProductionOperation.EnqueueRepeat;
                    int refundable = queued.LastOrder - (field || HeadInProgress(replica, product) ? 1 : 0);
                    Add(ref prediction.Refund, price, math.max(0, refundable));
                }
            }
            else if (kind == C3ProductionCommandKind.Enqueue)
            {
                if (!queued.Repeat)
                {
                    C3PlayerResourceLedger ledger = Available(resources);
                    int admitted = field && queued.Count == 0 ? 1 : 0;
                    int paid = ledger.DebitBatch(price, amount - admitted);
                    admitted += paid;

                    prediction.Operation = ProductionOperation.Enqueue;
                    prediction.Amount = admitted;
                    Add(ref prediction.Spent, price, paid);
                }
            }
            else if (amount == -1)
            {
                if (queued.Repeat)
                {
                    prediction.Operation = ProductionOperation.CancelRepeat;
                    if (HeadInProgress(replica, product)) Add(ref prediction.Refund, price, 1);
                }
            }
            else
            {
                int cancelled = math.min(amount, queued.Count);
                prediction.Operation = ProductionOperation.Cancel;
                prediction.Amount = cancelled;
                Add(ref prediction.Refund, price, field ? math.min(cancelled, queued.Count - 1) : cancelled);
            }

            Changed();
        }

        internal void Research(ulong requestId, WorldEntityId host, C3ResearchId research, C3ResearchCommandKind kind)
        {
            Prediction prediction = Issue(requestId);
            prediction.Host = host;
            prediction.HasResearch = true;
            prediction.Research = kind == C3ResearchCommandKind.Start ? research : default;
            if (kind == C3ResearchCommandKind.Start &&
                C3WorldCatalogAccess.Get(EntityManager).Research.TryGet(research, out var definition))
            {
                Add(ref prediction.Spent, definition.Costs, 1);
                prediction.ResearchStartedTick = SystemAPI.TryGetSingleton(out C3ReplicaClock clock)
                    ? (ulong)math.max(0, clock.EstimatedServerTick) : 0;
                prediction.ResearchFinishTick = prediction.ResearchStartedTick +
                    (ulong)Math.Max(1, Math.Ceiling(definition.DurationSeconds * 32));
            }

            Changed();
        }

        // The server's trade (C3MarketSystem.Apply) at the rates this client
        // shows: it sells at most what is held, and the next trade quotes at
        // the rates this one moved.
        internal void MarketTrade(ulong requestId, C3MarketTradeCommand trade)
        {
            if (!TryResources(out C3LocalPlayerResourceState resources, out _) ||
                !TryMarketRates(out C3MarketRates rates)) return;
            int sold = math.min(trade.Amount, math.max(0, Available(resources).Available(trade.Sell)));
            int bought = rates.Quote(trade.Sell, trade.Buy, sold);
            // The server refuses a trade that buys nothing; its reply says why.
            if (bought == 0) return;
            Prediction prediction = Issue(requestId);
            prediction.HasTrade = true;
            prediction.Sell = trade.Sell;
            prediction.Buy = trade.Buy;
            prediction.Sold = sold;
            prediction.Bought = bought;
            prediction.Spent.Credit(trade.Sell, sold);
            prediction.Refund.Credit(trade.Buy, bought);
            Changed();
        }

        // The replicated market rates after this client's unsettled trades.
        public bool TryMarketRates(out C3MarketRates rates)
        {
            rates = default;
            if (marketStates.CalculateEntityCount() != 1) return false;
            rates = marketStates.GetSingleton<C3MarketRates>();
            foreach (Prediction prediction in predictions)
                if (prediction.HasTrade) rates.Trade(prediction.Sell, prediction.Buy, prediction.Sold, prediction.Bought, C3WorldCatalogAccess.Get(EntityManager).Market);
            return true;
        }

        // The server's reply to an economy command: one per producer of a
        // production command, in order, or one refusal for all of it.
        internal void Settle(in C3EconomyCommandResult result)
        {
            if (result.Reason == C3EconomyBlockReason.Rejected)
            {
                for (int index = predictions.Count - 1; index >= 0; index--)
                    if (predictions[index].RequestId == result.RequestId) Drop(index);
                Changed();
                return;
            }

            for (int index = 0; index < predictions.Count; index++)
            {
                Prediction prediction = predictions[index];
                if (prediction.RequestId != result.RequestId || prediction.Settled) continue;
                // A batch the server stopped short keeps the sites it laid:
                // they hand over by place like a success, and the rest go at
                // the horizon. Refused outright, it laid none.
                if (result.Reason == C3EconomyBlockReason.None || prediction.Batch &&
                    result.Reason is not (C3EconomyBlockReason.InvalidConstruction or C3EconomyBlockReason.Rejected))
                {
                    prediction.Settled = true;
                    prediction.Tick = result.Tick;
                    return;
                }

                Drop(index);
                Changed();
                return;
            }
        }

        // The producer's queue for a product as its owner should see it: the
        // replicated entry after this client's unsettled production commands.
        // A research this client started and the server has not settled.
        public bool StartsResearch(C3ResearchId research) => ResearchStarts(research) > 0;

        // How many starts of a research this client sent that the server has
        // not settled: one per host, each paid already.
        public int ResearchStarts(C3ResearchId research)
        {
            int starts = 0;
            foreach (Prediction prediction in predictions)
                if (prediction.HasResearch && prediction.Research.Equals(research)) starts++;
            return starts;
        }

        public C3QueuedProduct Queued(Entity producer, C3NationUnitId product)
        {
            foreach (C3QueuedProduct queued in View(producer))
            {
                if (!queued.Product.Equals(product)) continue;
                C3QueuedProduct current = queued;
                // Queue membership is cached by record tick; the sampled
                // progress changes every presented frame between records.
                if (current.IsActive && EntityManager.HasComponent<C3ProductionReplicaState>(producer))
                {
                    C3ProductionReplicaState head = EntityManager.GetComponentData<C3ProductionReplicaState>(producer);
                    current.ProgressRatio = head.Product.Equals(product) ? head.ProgressRatio : 0f;
                }
                return current;
            }
            return new C3QueuedProduct { Product = product };
        }

        // Everything the producer has queued, a repeat order counting one,
        // as the original loads a new order.
        public int QueuedTotal(Entity producer)
        {
            int total = 0;
            foreach (C3QueuedProduct queued in View(producer)) total += queued.Count + (queued.Repeat ? 1 : 0);
            return total;
        }

        private List<C3QueuedProduct> View(Entity producer)
        {
            ulong tick = EntityManager.HasComponent<C3ProductionReplicaState>(producer)
                ? EntityManager.GetComponentData<C3ProductionReplicaState>(producer).Tick
                : 0;
            if (!queueViews.TryGetValue(producer, out QueueView? view))
            {
                queueViews.Add(producer, view = new QueueView());
            }
            else if (view.Version == Version && view.Tick == tick)
            {
                return view.Products;
            }

            view.Version = Version;
            view.Tick = tick;
            view.Products.Clear();
            if (EntityManager.HasBuffer<C3ProductionReplicaEntry>(producer))
            {
                foreach (C3ProductionReplicaEntry entry in EntityManager.GetBuffer<C3ProductionReplicaEntry>(producer))
                {
                    view.Products.Add(new C3QueuedProduct
                    {
                        Product = entry.Product, Count = entry.Count, LastOrder = entry.LastOrder, Repeat = entry.Repeat
                    });
                }
            }

            ulong id = EntityManager.GetComponentData<WorldEntityIdentity>(producer).Id.Value;
            foreach (Prediction prediction in predictions)
            {
                if (prediction.Producer.Value != id || prediction.Operation == ProductionOperation.None) continue;
                int index = 0;
                while (index < view.Products.Count && !view.Products[index].Product.Equals(prediction.Product)) index++;
                C3QueuedProduct queued = index < view.Products.Count
                    ? view.Products[index]
                    : new C3QueuedProduct { Product = prediction.Product };
                Apply(ref queued, prediction);
                if (index < view.Products.Count) view.Products[index] = queued;
                else view.Products.Add(queued);
            }

            C3ProductionReplicaState head = EntityManager.HasComponent<C3ProductionReplicaState>(producer)
                ? EntityManager.GetComponentData<C3ProductionReplicaState>(producer) : default;
            int active = view.Products.FindIndex(item => item.Product.Equals(head.Product) && (item.Count > 0 || item.Repeat));
            if (active < 0) active = view.Products.FindIndex(item => item.Count > 0 || item.Repeat);
            if (active >= 0)
            {
                C3QueuedProduct queued = view.Products[active];
                queued.IsActive = true;
                view.Products[active] = queued;
            }

            return view.Products;
        }

        private static void Apply(ref C3QueuedProduct queued, Prediction prediction)
        {
            switch (prediction.Operation)
            {
                case ProductionOperation.Enqueue:
                    queued.LastOrder = queued.Count > 0 ? queued.LastOrder + prediction.Amount : prediction.Amount;
                    queued.Count += prediction.Amount;
                    break;
                case ProductionOperation.EnqueueRepeat:
                    // The last finite order becomes the repeat order.
                    queued.Count -= queued.LastOrder;
                    queued.LastOrder = queued.Count;
                    queued.Repeat = true;
                    break;
                case ProductionOperation.Cancel:
                    // Cancels take from the back (C3ProductionSystem.Cancel).
                    queued.Count -= prediction.Amount;
                    queued.LastOrder = queued.LastOrder > prediction.Amount
                        ? queued.LastOrder - prediction.Amount
                        : queued.Count;
                    break;
                case ProductionOperation.CancelRepeat:
                    queued.Repeat = false;
                    break;
            }
        }

        // The research a host is predicted to be working on, while a start or
        // cancel of it is unsettled.
        public bool TryPredictedResearch(ulong host, out C3ResearchId research)
        {
            research = default;
            bool found = false;
            foreach (Prediction prediction in predictions)
            {
                if (!prediction.HasResearch || prediction.Host.Value != host) continue;
                research = prediction.Research;
                found = true;
            }

            return found;
        }

        // The rally point a host is predicted to have, while this client's
        // last rally command for it is unanswered or not yet replicated.
        public bool TryPredictedRallyPoint(ulong host, out float2 point)
        {
            point = default;
            bool found = false;
            foreach (Prediction prediction in predictions)
            {
                if (prediction.RallyHost.Value != host) continue;
                point = prediction.RallyPoint;
                found = true;
            }

            return found;
        }

        public C3ResearchHostState ResearchHost(ulong host, C3ResearchHostState state)
        {
            foreach (Prediction prediction in predictions)
            {
                if (!prediction.HasResearch || prediction.Host.Value != host) continue;
                state.Research = C3WorldCatalogAccess.Get(EntityManager).Match.ResearchIndexOrNone(prediction.Research);
                state.StartedTick = prediction.ResearchStartedTick;
                state.FinishTick = prediction.ResearchFinishTick;
            }
            return state;
        }

        protected override void OnUpdate()
        {
            SettleSquads();
            if (predictions.Count == 0) return;
            bool hasResources = TryResources(out _, out ulong resourceTick);
            ulong economyTick = TryEconomyState(out C3LocalEconomyState? economy) ? economy!.Tick : 0;
            ulong marketTick = marketStates.CalculateEntityCount() == 1
                ? marketStates.GetSingleton<C3MarketReplicaState>().ServerTick
                : 0;
            bool hasClock = SystemAPI.TryGetSingleton(out C3ReplicaClock clock) && clock.IsSynchronized != 0;
            double now = World.Time.ElapsedTime;
            bool changed = false;
            for (int index = predictions.Count - 1; index >= 0; index--)
            {
                Prediction prediction = predictions[index];
                if (!prediction.Settled)
                {
                    if (now - prediction.IssuedAt <= UnsettledSeconds) continue;
                    Drop(index);
                    changed = true;
                    continue;
                }

                bool expired = !hasClock || clock.ViewTick > prediction.Tick + 4d * clock.PresentationDelayTicks;
                if (!prediction.CostReleased && (expired || hasResources && resourceTick >= prediction.Tick ||
                        IsZero(prediction.Spent) && IsZero(prediction.Refund)))
                {
                    prediction.CostReleased = true;
                    changed = true;
                }

                if (prediction.Producer.IsValid && (expired || ProducerCaughtUp(prediction.Producer, prediction.Tick)))
                {
                    prediction.Producer = default;
                    changed = true;
                }

                if (prediction.HasResearch && (expired || economyTick >= prediction.Tick))
                {
                    prediction.HasResearch = false;
                    changed = true;
                }

                if (prediction.HasTrade && (expired || marketTick >= prediction.Tick))
                {
                    prediction.HasTrade = false;
                    changed = true;
                }

                if (prediction.RallyHost.IsValid && (expired || RallyReplicated(prediction)))
                {
                    prediction.RallyHost = default;
                    changed = true;
                }

                if (prediction.Sites.Count != 0) HandOffSites(prediction, expired);
                if (prediction.IsDone) predictions.RemoveAt(index);
            }

            if (changed) Changed();
        }

        private Prediction Issue(ulong requestId)
        {
            var prediction = new Prediction { RequestId = requestId, IssuedAt = World.Time.ElapsedTime };
            predictions.Add(prediction);
            return prediction;
        }

        // The replica starts over (C3ClientReplicationReceiveSystem.ResetReplica):
        // no prediction is answered any more, nor expires on a rewound clock.
        internal void DropAll()
        {
            for (int index = predictions.Count - 1; index >= 0; index--) Drop(index);
            // The members show what the server last said of them.
            foreach (SquadPrediction squad in squads)
                for (int index = 0; index < squad.Members.Length; index++)
                    if (!Settled(squad, index))
                        EntityManager.SetComponentData(squad.Members[index], squad.Server[index]);
            squads.Clear();
            claims.Clear();
            squadOutcomes.Clear();
            SquadsDropped++;
            queueViews.Clear();
            Changed();
        }

        private void Drop(int index)
        {
            foreach (Entity site in predictions[index].Sites)
                if (EntityManager.Exists(site)) EntityManager.DestroyEntity(site);
            predictions.RemoveAt(index);
        }

        private bool ProducerCaughtUp(WorldEntityId producer, ulong tick)
        {
            if (!World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>()
                    .TryGetReplicaEntity(producer.Value, out Entity entity)) return true;
            return EntityManager.HasComponent<C3ProductionReplicaState>(entity) &&
                EntityManager.GetComponentData<C3ProductionReplicaState>(entity).Tick >= tick;
        }

        // The replica holds the predicted point: the marker stays where it is
        // as the prediction gives way. A host gone has nothing left to show.
        private bool RallyReplicated(Prediction prediction)
        {
            if (!World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>()
                    .TryGetReplicaEntity(prediction.RallyHost.Value, out Entity entity)) return true;
            return EntityManager.HasComponent<C3RallyPoint>(entity) &&
                math.all(EntityManager.GetComponentData<C3RallyPoint>(entity).Position == prediction.RallyPoint);
        }

        private bool HeadInProgress(Entity producer, C3NationUnitId product)
        {
            if (!EntityManager.HasComponent<C3ProductionReplicaState>(producer)) return false;
            C3ProductionReplicaState head = EntityManager.GetComponentData<C3ProductionReplicaState>(producer);
            return head.Product.Equals(product) && head.ProgressRatio > 0f;
        }

        private bool IsField(C3WorldCatalogs catalogs, Entity producer, C3NationUnitId product)
        {
            if (!EntityManager.HasComponent<C3NationUnitIndex>(producer) ||
                !catalogs.Production.TryGetMenu(C3WorldCatalogAccess.IdOf(EntityManager, producer),
                    out IReadOnlyList<C3ProductionOption>? options)) return false;
            foreach (C3ProductionOption option in options)
                if (option.Product.Equals(product)) return option.Kind == C3ProductionKind.Field;
            return false;
        }

        // A predicted site gives way once the server's site at its place is
        // drawn, or past the horizon when none came (a wall cell the server
        // skipped, a site destroyed at once).
        private void HandOffSites(Prediction prediction, bool expired)
        {
            using NativeArray<Entity> real = realSites.ToEntityArray(Allocator.Temp);
            for (int index = prediction.Sites.Count - 1; index >= 0; index--)
            {
                Entity predicted = prediction.Sites[index];
                if (!EntityManager.Exists(predicted))
                {
                    prediction.Sites.RemoveAt(index);
                    continue;
                }

                float2 position = EntityManager.GetComponentData<LocalTransform>(predicted).Position.xz;
                PlayerSlotId owner = EntityManager.GetComponentData<WorldEntityOwner>(predicted).SlotId;
                bool replaced = false;
                foreach (Entity candidate in real)
                {
                    // Two sites never share a place, so the place names it.
                    if (EntityManager.GetComponentData<WorldEntityOwner>(candidate).SlotId != owner ||
                        math.distancesq(EntityManager.GetComponentData<LocalTransform>(candidate).Position.xz,
                            position) > 0.0001f)
                    {
                        continue;
                    }

                    replaced = IsPresented(candidate);
                    break;
                }

                if (!replaced && !expired) continue;
                EntityManager.DestroyEntity(predicted);
                prediction.Sites.RemoveAt(index);
            }
        }

        private Entity SpawnSite(PlayerSlotId slot, C3ConstructionDefinition definition,
            ContentId content, IReadOnlyList<int2> footprint, int obstaclePriority, float2 position, float height)
        {
            if (nextPredictedId <= PredictedIdFloor)
                throw new InvalidOperationException("The predicted site id range is exhausted.");
            ulong id = nextPredictedId--;
            Entity entity = EntityManager.CreateEntity(
                typeof(WorldEntityIdentity), typeof(WorldContentReference), typeof(WorldEntityType),
                typeof(WorldEntityOwner), typeof(WorldEntitySelectable), typeof(C3ConstructionSite),
                typeof(C3LifeState), typeof(LocalTransform), typeof(LocalToWorld), typeof(C3PredictedSite));
            EntityManager.SetComponentData(entity, new WorldEntityIdentity { Id = new WorldEntityId(id) });
            EntityManager.SetComponentData(entity, new C3PredictedSite { Building = definition.Id });
            EntityManager.SetComponentData(entity, new WorldContentReference { Id = content });
            EntityManager.SetComponentData(entity, new WorldEntityType { Kind = WorldObjectKind.Building });
            EntityManager.SetComponentData(entity, new WorldEntityOwner { SlotId = slot });
            EntityManager.SetComponentData(entity, new C3ConstructionSite
            {
                DurationSeconds = definition.DurationSeconds,
                Status = C3ConstructionStatus.Unfinished
            });
            EntityManager.SetComponentData(entity, new C3LifeState { Kind = C3LifeKind.Alive });
            EntityManager.SetComponentData(entity, LocalTransform.FromPosition(new float3(position.x, height, position.y)));
            C3NavigationObstacleCommandResult stamped =
                C3NavigationObstacleCommands.Stamp(EntityManager, entity, obstaclePriority, footprint, id);
            if (stamped != C3NavigationObstacleCommandResult.Queued)
            {
                EntityManager.DestroyEntity(entity);
                throw new InvalidOperationException($"Could not stamp a predicted construction site: {stamped}.");
            }

            EntityManager.SetName(entity, "C3 Predicted Site");
            return entity;
        }

        private void Changed()
        {
            Version++;
            deadQueueViews.Clear();
            foreach (Entity producer in queueViews.Keys)
                if (!EntityManager.Exists(producer)) deadQueueViews.Add(producer);
            foreach (Entity producer in deadQueueViews) queueViews.Remove(producer);
            C3PlayerResourceLedger reserved = default, refunding = default;
            foreach (Prediction prediction in predictions)
            {
                if (prediction.CostReleased) continue;
                Sum(ref reserved, prediction.Spent);
                Sum(ref refunding, prediction.Refund);
            }

            Reserved = reserved;
            Refunding = refunding;
        }

        private static bool IsZero(in C3PlayerResourceLedger value) =>
            value.Food == 0 && value.Wood == 0 && value.Stone == 0 && value.Gold == 0 && value.Iron == 0 &&
            value.Coal == 0;

        private static void Sum(ref C3PlayerResourceLedger total, in C3PlayerResourceLedger value)
        {
            total.Food += value.Food;
            total.Wood += value.Wood;
            total.Stone += value.Stone;
            total.Gold += value.Gold;
            total.Iron += value.Iron;
            total.Coal += value.Coal;
        }

        private static void Add(ref C3PlayerResourceLedger total, IReadOnlyList<C3ResourceCost> price, int times)
        {
            foreach (C3ResourceCost cost in price) total.Credit(cost.Kind, checked(cost.Amount * times));
        }

        private static bool Contains(IReadOnlyCollection<int2> cells, int2 cell)
        {
            foreach (int2 candidate in cells)
                if (candidate.Equals(cell)) return true;
            return false;
        }

        private bool TryResources(out C3LocalPlayerResourceState state, out ulong tick)
        {
            state = default;
            tick = 0;
            if (resourceStates.CalculateEntityCount() != 1) return false;
            state = resourceStates.GetSingleton<C3LocalPlayerResourceState>();
            tick = state.ServerTick;
            return true;
        }

        private bool TryEconomyState(out C3LocalEconomyState? state)
        {
            state = C3ClientReplicationReceiveSystem.LocalEconomyOf(EntityManager);
            return state != null;
        }

        private bool TryEconomy(out C3PlayerEconomyState? economy)
        {
            economy = TryEconomyState(out C3LocalEconomyState? state) ? state!.Player : null;
            return economy != null;
        }
    }
}
