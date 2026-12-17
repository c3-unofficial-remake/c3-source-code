// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Bot;
using C3Gameplay;
using C3Lua;
using C3Navigation;
using C3World;
using Unity.Entities;
using Unity.Mathematics;

namespace C3Scripting
{
    // A node of the catalog's projectile graph, as a shot in flight names it
    // (server.combat.projectiles): how it travels (C3ProjectilePropagation),
    // how many children its landing spawns at least and at most, those
    // children's nodes, and the nodes launched with it.
    [C3LuaRecord]
    internal sealed class C3ScriptProjectileNode
    {
        public int Node;
        public C3ProjectilePropagation Propagation;
        public int ChildrenMinimum;
        public int ChildrenMaximum;
        public List<int> Children = new();
        public List<int> Sync = new();
    }

    internal sealed partial class C3ServerScripts
    {
        // The projectile graph of the definition's weapon (server.catalog.weapons'
        // position, from 1): its root first, then every node it reaches through
        // its children and the nodes launched with them; none for a weapon
        // that fires no projectile.
        [C3ScriptFunction("catalog.projectiles")]
        private List<C3ScriptProjectileNode> ProjectileGraph(uint definition, int weapon)
        {
            Unity.Entities.EntityManager entities = Entities;
            using Unity.Entities.EntityQuery catalogs = entities.CreateEntityQuery(
                Unity.Entities.ComponentType.ReadOnly<C3NationUnitCatalogReference>());
            ref C3NationUnitCatalogBlob catalog = ref catalogs.GetSingleton<C3NationUnitCatalogReference>().Blob.Value;
            if (definition == 0 || definition >= catalog.NationUnits.Length)
                throw new C3LuaException($"server.catalog.projectiles: no definition is numbered {definition}.");
            ref C3GameplayDefinitionBlob owner = ref catalog.DefinitionAt((int)definition);
            if (weapon < 1 || weapon > owner.WeaponCount)
                throw new C3LuaException($"server.catalog.projectiles: definition {definition} carries no weapon {weapon}.");
            var answer = new List<C3ScriptProjectileNode>();
            int root = C3CombatDefinitions.WeaponAtPhysical(ref owner, (byte)(weapon - 1)).ProjectileRootIndex;
            if (root < 0) return answer;
            var seen = new HashSet<int> { root };
            var pending = new Queue<int>();
            pending.Enqueue(root);
            while (pending.Count > 0)
            {
                int index = pending.Dequeue();
                ref C3ProjectileNodeBlob node = ref catalog.Projectiles[index];
                var record = new C3ScriptProjectileNode
                {
                    Node = index, Propagation = node.Propagation, ChildrenMinimum = node.Children.Minimum,
                    ChildrenMaximum = node.Children.Maximum
                };
                for (int child = 0; child < node.Children.Nodes.Length; child++)
                    record.Children.Add(node.Children.Nodes[child]);
                for (int sync = 0; sync < node.SyncNodes.Length; sync++)
                    record.Sync.Add(node.SyncNodes[sync]);
                foreach (int next in System.Linq.Enumerable.Concat(record.Children, record.Sync))
                    if (seen.Add(next)) pending.Enqueue(next);
                answer.Add(record);
            }
            return answer;
        }
    }

    // A definition's weapon: its kind (C3WeaponKind), whether it holds its
    // ready stance after a shot rather than lowering the weapon, its reload
    // in ticks, and its ranges as the catalog has them: the minimum, the
    // maximum and what is added to it, before research and spread.
    [C3LuaRecord]
    internal sealed class C3ScriptWeapon
    {
        public C3WeaponKind Kind;
        public bool KeepsReadyStance;
        public int RecoveryTicks;
        public float MinimumRange;
        public float MaximumRange;
        public float AddedRange;
    }

    // A formation a leader forms (C3Formation): its number, as a move or
    // squad command takes it, its name and group in the leader's
    // recruitment (from 1), its size and its slots, the troops' first and
    // the officers' after them, as a member's slot counts them.
    [C3LuaRecord]
    internal sealed class C3ScriptFormation
    {
        public int Id;
        public string Name = string.Empty;
        public int Group;
        public int Symmetry;
        public int Units;
        public int Officers;
        public int Width;
        public int Height;
        public List<C3ScriptFormationSlot> Slots = new();
    }

    // A formation slot's column and row (row 0 the front), and whether an
    // officer stands there.
    [C3LuaRecord]
    internal sealed class C3ScriptFormationSlot
    {
        public int Column;
        public int Row;
        public bool Officer;
    }

    // A definition's catalog motion: the distance (metres) and turn
    // (radians) of one step, and the milliseconds between steps.
    [C3LuaRecord]
    internal sealed class C3ScriptMotion
    {
        public float MoveDistancePerStep;
        public int MoveStepIntervalMilliseconds;
        public float TurnRadiansPerStep;
        public int TurnStepIntervalMilliseconds;
    }

    // A research of the catalog: its "country/research" name, the number
    // a host's research state (server.components.ResearchHostState) holds
    // it by, its effect (C3UpgradeEffectType) and that effect's amount,
    // and the "country/object" definitions it acts on.
    [C3LuaRecord]
    internal sealed class C3ScriptResearch
    {
        public string Name = string.Empty;
        public double Index;
        public C3UpgradeEffectType Effect;
        public float Amount;
        public List<string> Targets = new();
    }

    // A building's construction as the catalog defines it: the ground
    // points of its footprint's navigation cells and its builder points,
    // from the building's position unturned, a mine's exit points (its
    // door last), its build time, and the gap the placement rule keeps
    // to another building, in metres.
    [C3LuaRecord]
    internal sealed class C3ScriptConstruction
    {
        public List<float2> Footprint = new();
        public List<float2> BuilderPoints = new();
        public List<float2> Exits = new();
        public float Seconds;
        public float Clearance;
    }

    // An animation cycle of a definition's ACL: its frame interval in
    // milliseconds and the cycle's frames.
    [C3LuaRecord]
    internal sealed class C3ScriptCycle
    {
        public int Interval;
        public int Frames;
    }

    internal sealed partial class C3ServerScripts
    {
        // The country's research, as the catalog lists it.
        [C3ScriptFunction("catalog.research")]
        private List<C3ScriptResearch> Research(string country)
        {
            C3WorldCatalogs catalogs = Server.Bootstrap.Catalogs;
            var answer = new List<C3ScriptResearch>();
            foreach (C3Research research in catalogs.Research.Definitions)
            {
                if (research.Id.NationSid.ToString() != country) continue;
                var record = new C3ScriptResearch
                {
                    Name = C3BotNames.Of(research.Id), Index = catalogs.Match.ResearchIndexOrNone(research.Id).Value,
                    Effect = research.EffectType, Amount = research.EffectValue
                };
                IReadOnlyList<C3NationUnitId> targets = research.Effect switch
                {
                    C3ResearchEffect.Access access => access.EnabledObjects,
                    C3ResearchEffect.LifePercent life => life.TargetDefinitions,
                    C3ResearchEffect.Shield shield => shield.TargetDefinitions,
                    C3ResearchEffect.Healing healing => healing.TargetDefinitions,
                    C3ResearchEffect.DefinitionStats stats => stats.TargetDefinitions,
                    _ => System.Array.Empty<C3NationUnitId>()
                };
                foreach (C3NationUnitId target in targets) record.Targets.Add(C3BotNames.Of(target));
                answer.Add(record);
            }
            return answer.Count > 0 ? answer : throw new C3LuaException($"server.catalog.research: no country {country} has research.");
        }

        // The match catalog number of an object name, as a map names it, in
        // the slot's country (slot 1 when left out), or of a "country/object"
        // name in that country: what server.spawn takes and rows answer as
        // definition. Resolve a name once, spawn often.
        [C3ScriptFunction("catalog.definition")]
        private uint Definition(string name, int? slot)
        {
            C3ServerSession session = Server;
            uint owner = (uint)(slot ?? 1);
            string? country = System.Linq.Enumerable.FirstOrDefault(session.Bootstrap.Blueprint.Participants,
                participant => participant.SlotId.Value == owner)?.CountrySid;
            if (name.IndexOf('/') is var separator and > 0)
            {
                country = name[..separator];
                name = name[(separator + 1)..];
            }
            C3NationUnitCatalog catalog = session.Bootstrap.Catalogs.NationUnits;
            return C3Objects.C3MapGameplayDefinitionAdapter.TryRuntimeDefinition(C3Objects.C3MapObjectKind.Unit, name, country, catalog,
                       out _, out C3NationUnitIndex index, out _) ||
                   C3Objects.C3MapGameplayDefinitionAdapter.TryRuntimeDefinition(C3Objects.C3MapObjectKind.Building, name, country, catalog,
                       out _, out index, out _)
                ? index.Value
                : throw new C3LuaException($"server.catalog.definition: no definition is named {name}.");
        }

        // The facts of a "country/object" definition, as the bot API's
        // definition reads them: its vision, hit points, score and the rest.
        // Every definition the editor's palette offers, as "country/object"
        // names in catalog order.
        [C3ScriptFunction("catalog.palette")]
        private List<string> Palette()
        {
            var answer = new List<string>();
            foreach (C3NationUnit unit in C3ObjectPalette.Definitions(Server.Bootstrap.Catalogs))
                answer.Add(unit.Id.NationSid + "/" + unit.Id.ObjectSid);
            return answer;
        }

        // How many passengers the ferry with that ID seats now, research
        // included; nil for an object that carries none.
        [C3ScriptFunction("transport.capacity")]
        private int? TransportCapacity(double id)
        {
            Entity ferry = Living(id, "server.transport.capacity");
            if (!Entities.HasComponent<C3Transport>(ferry)) return null;
            return Server.World.GetExistingSystemManaged<C3TransportSystem>().Capacity(ferry);
        }

        // The "country/object" name of a definition number (catalog.definition's
        // inverse); nil when out of range.
        [C3ScriptFunction("catalog.name")]
        private string? DefinitionName(uint definition)
        {
            C3NationUnitCatalog catalog = Server.Bootstrap.Catalogs.NationUnits;
            if (definition == 0 || definition > catalog.Count) return null;
            return C3BotNames.Of(catalog.DefinitionAt(new C3NationUnitIndex { Value = definition }).Id);
        }

        [C3ScriptFunction("catalog.facts")]
        private DefinitionFacts Facts(string name) => C3BotCatalogFacts.Definition(Entities, name) is { Known: true } facts
            ? facts
            : throw new C3LuaException($"server.catalog.facts: no definition is named {name}.");

        // The weapons of the definition numbered so (server.catalog.definition's
        // number), first to last; none for one that carries none.
        [C3ScriptFunction("catalog.weapons")]
        private List<C3ScriptWeapon> Weapons(uint definition)
        {
            C3NationUnitCatalog catalog = Server.Bootstrap.Catalogs.NationUnits;
            if (definition == 0 || definition > catalog.Count)
                throw new C3LuaException($"server.catalog.weapons: no definition is numbered {definition}.");
            var answer = new List<C3ScriptWeapon>();
            foreach (C3WeaponMountDefinition weapon in catalog.DefinitionAt(new C3NationUnitIndex { Value = definition }).Definition.Combat.Weapons)
                answer.Add(new C3ScriptWeapon
                {
                    Kind = weapon.Kind, KeepsReadyStance = weapon.KeepsReadyStance, RecoveryTicks = weapon.Definition.RecoveryTicks,
                    MinimumRange = weapon.Definition.MinimumRange, MaximumRange = weapon.Definition.MaximumRange,
                    AddedRange = weapon.Definition.AddedRange
                });
            return answer;
        }

        // How often, in milliseconds, a unit of the definition numbered so
        // (server.catalog.definition's number) runs its state machine: an
        // idle one takes up an attack order on its next pass.
        [C3ScriptFunction("catalog.decision_interval")]
        private int DecisionInterval(uint definition)
        {
            C3NationUnitCatalog catalog = Server.Bootstrap.Catalogs.NationUnits;
            if (definition == 0 || definition > catalog.Count)
                throw new C3LuaException($"server.catalog.decision_interval: no definition is numbered {definition}.");
            return catalog.DefinitionAt(new C3NationUnitIndex { Value = definition }).Definition.Combat.DecisionIntervalMilliseconds;
        }

        // The motion of the definition numbered so (server.catalog.definition's
        // number) as the catalog has it, before research; nil for one that
        // does not move.
        [C3ScriptFunction("catalog.motion")]
        private C3ScriptMotion? Motion(uint definition)
        {
            C3NationUnitCatalog catalog = Server.Bootstrap.Catalogs.NationUnits;
            if (definition == 0 || definition > catalog.Count)
                throw new C3LuaException($"server.catalog.motion: no definition is numbered {definition}.");
            if (catalog.DefinitionAt(new C3NationUnitIndex { Value = definition }).Definition.UnitMotion is not { } motion) return null;
            return new C3ScriptMotion
            {
                MoveDistancePerStep = motion.MoveDistancePerStep, MoveStepIntervalMilliseconds = motion.MoveStepIntervalMilliseconds,
                TurnRadiansPerStep = motion.TurnRadiansPerStep, TurnStepIntervalMilliseconds = motion.TurnStepIntervalMilliseconds
            };
        }

        // The formations the leader definition (server.catalog.definition's
        // number) forms a squad in, by group; none for one that leads none.
        [C3ScriptFunction("catalog.formations")]
        private List<C3ScriptFormation> Formations(uint leader)
        {
            C3WorldCatalogs catalogs = Server.Bootstrap.Catalogs;
            if (leader == 0 || leader > catalogs.NationUnits.Count)
                throw new C3LuaException($"server.catalog.formations: no definition is numbered {leader}.");
            C3NationUnitId unit = catalogs.NationUnits.DefinitionAt(new C3NationUnitIndex { Value = leader }).Id;
            List<C3ScriptFormation> answer = new();
            if (!catalogs.Formations.TryGetRecruitment(unit.NationSid.ToString(), unit.ObjectSid.ToString(),
                    out C3FormationRecruitment? recruitment)) return answer;
            for (int group = 0; group < recruitment.FormationMasks.Count; group++)
            foreach (int id in recruitment.FormationMasks[group])
            {
                if (!catalogs.Formations.TryGet(id, out C3Formation formation)) continue;
                var record = new C3ScriptFormation
                {
                    Id = formation.Id, Name = formation.Sid, Group = group + 1, Symmetry = formation.Symmetry,
                    Units = formation.UnitCount, Officers = formation.OfficerCount, Width = formation.Width,
                    Height = formation.Height
                };
                foreach (bool officers in new[] { false, true })
                foreach (C3FormationSlot slot in formation.Slots)
                    if (slot.IsOfficer == officers)
                        record.Slots.Add(new C3ScriptFormationSlot { Column = slot.Column, Row = slot.Row, Officer = slot.IsOfficer });
                answer.Add(record);
            }
            return answer;
        }

        // The construction of the definition numbered so (server.catalog.definition's
        // number); nil for one nobody builds.
        [C3ScriptFunction("catalog.construction")]
        private C3ScriptConstruction? Construction(uint definition)
        {
            C3WorldCatalogs catalogs = Server.Bootstrap.Catalogs;
            if (definition == 0 || definition > catalogs.NationUnits.Count)
                throw new C3LuaException($"server.catalog.construction: no definition is numbered {definition}.");
            if (!catalogs.Construction.TryGetDefinition(catalogs.NationUnits.DefinitionAt(new C3NationUnitIndex { Value = definition }).Id,
                    out C3ConstructionDefinition? construction)) return null;
            var answer = new C3ScriptConstruction
            {
                Seconds = construction.DurationSeconds,
                Clearance = construction.Placement.BuildingClearanceCells * C3ConstructionPlacement.NavigationCellSize
            };
            foreach (int2 cell in construction.Footprint)
                answer.Footprint.Add(new float2(cell.x, -cell.y) * C3ConstructionPlacement.NavigationCellSize);
            answer.BuilderPoints.AddRange(construction.BuilderPoints(construction.MaximumBuilderCount));
            if (construction.Mine != null)
                foreach (float3 exit in construction.Mine.ExitPoints) answer.Exits.Add(exit.xz);
            return answer;
        }

        // The menu of the object with that ID as its owner has it now, as
        // the bot API's host options read it: what it builds when
        // construction, else what it produces and researches.
        [C3ScriptFunction("catalog.menu")]
        private HostOptions Menu(double id, bool construction)
        {
            EntityManager entities = Entities;
            Entity host = Standing(id);
            if (host == Entity.Null || !entities.HasComponent<WorldEntityOwner>(host))
                throw new C3LuaException($"server.catalog.menu: no object {id}.");
            uint slot = entities.GetComponentData<WorldEntityOwner>(host).SlotId.Value;
            if (!C3EconomyAuthority.TryGetPlayer(entities, slot, out _, out C3PlayerEconomyState economy))
                throw new C3LuaException($"server.catalog.menu: object {id} has no player.");
            C3ResearchHostState state = !construction && entities.HasComponent<C3ResearchHostState>(host)
                ? entities.GetComponentData<C3ResearchHostState>(host)
                : default;
            HostOptions answer = C3BotCatalogFacts.Build(C3BotNames.Of, Server.Bootstrap.Catalogs, economy,
                C3WorldCatalogAccess.IdOf(entities, host), construction, state);
            answer.HostId = (ulong)id;
            return answer;
        }

        // The cycle of the definition's ACL that plays state (server.enums.AnimationCycleState)
        // from that state; nil where it has none.
        [C3ScriptFunction("catalog.cycle")]
        private C3ScriptCycle? Cycle(uint definition, C3AnimationCycleState state)
        {
            EntityManager entities = Entities;
            if (definition == 0 || definition > Server.Bootstrap.Catalogs.NationUnits.Count)
                throw new C3LuaException($"server.catalog.cycle: no definition is numbered {definition}.");
            using EntityQuery catalogs = entities.CreateEntityQuery(ComponentType.ReadOnly<C3NationUnitCatalogReference>());
            ref C3AnimationCyclesBlob animationCycles = ref catalogs.GetSingleton<C3NationUnitCatalogReference>().Blob.Value
                .DefinitionAt(new C3NationUnitIndex { Value = definition }.BlobArrayIndex).AnimationCycles;
            int cycle = C3AnimationCycles.Find(ref animationCycles, state, state);
            return cycle < 0 ? null : new C3ScriptCycle { Interval = animationCycles.IntervalMilliseconds, Frames = C3AnimationCycles.Frames(ref animationCycles, cycle) };
        }
    }

    // A clip a definition's ACL names: its first frame in the model and its
    // frame count.
    [C3LuaRecord]
    internal sealed class C3ScriptClip
    {
        public int First;
        public int Frames;
    }

    // How a definition's weapon animates: the ACL slot its clips are
    // numbered by (prepare{slot}, attack{slot}, idle{slot}), the
    // milliseconds a frame of its attack takes, and those a frame of the
    // walk its charge raises it in takes.
    [C3LuaRecord]
    internal sealed class C3ScriptWeaponAnimation
    {
        public int Slot;
        public int Interval;
        public int Charge;
    }

    internal sealed partial class C3ServerScripts
    {
        // The match's baked catalog, once the definition numbered so
        // (server.catalog.definition's number) is known to be in it.
        private Unity.Entities.BlobAssetReference<C3NationUnitCatalogBlob> AnimatedCatalog(uint definition, string function)
        {
            if (definition == 0 || definition > Server.Bootstrap.Catalogs.NationUnits.Count)
                throw new C3LuaException($"{function}: no definition is numbered {definition}.");
            using Unity.Entities.EntityQuery catalogs = Entities.CreateEntityQuery(
                Unity.Entities.ComponentType.ReadOnly<C3NationUnitCatalogReference>());
            return catalogs.GetSingleton<C3NationUnitCatalogReference>().Blob;
        }

        // The clip of that name (idle1, prepare0, walk) the definition's ACL
        // plays; nil where it names none.
        [C3ScriptFunction("catalog.clip")]
        private C3ScriptClip? Clip(uint definition, string name)
        {
            Unity.Entities.BlobAssetReference<C3NationUnitCatalogBlob> catalog = AnimatedCatalog(definition, "server.catalog.clip");
            ref C3AnimationCyclesBlob animationCycles = ref catalog.Value.DefinitionAt((int)definition).AnimationCycles;
            for (int index = 0; index < animationCycles.Steps.Length; index++)
                if (animationCycles.Steps[index].Kind == C3AnimationStepKind.Clip && animationCycles.ClipNames[animationCycles.Steps[index].ClipName].ToString() == name)
                    return new C3ScriptClip { First = animationCycles.Steps[index].Clip.x, Frames = animationCycles.Steps[index].Clip.y };
            return null;
        }

        // The frames the definition's ACL plays switching from one state
        // (enums.AnimationCycleState) to another before the state's own cycle; 0 where
        // it lists no transition between them.
        [C3ScriptFunction("catalog.transition")]
        private int Transition(uint definition, C3AnimationCycleState from, C3AnimationCycleState to)
        {
            Unity.Entities.BlobAssetReference<C3NationUnitCatalogBlob> catalog = AnimatedCatalog(definition, "server.catalog.transition");
            return C3AnimationCycles.TransitionFrames(ref catalog.Value.DefinitionAt((int)definition).AnimationCycles, to, from);
        }

        // How the definition's weapons animate, first to last as
        // server.catalog.weapons lists them.
        [C3ScriptFunction("catalog.weapon_animations")]
        private List<C3ScriptWeaponAnimation> WeaponAnimations(uint definition)
        {
            Unity.Entities.BlobAssetReference<C3NationUnitCatalogBlob> catalog = AnimatedCatalog(definition, "server.catalog.weapon_animations");
            ref C3GameplayDefinitionBlob unit = ref catalog.Value.DefinitionAt((int)definition);
            var answer = new List<C3ScriptWeaponAnimation>();
            for (byte index = 0; index < unit.WeaponCount; index++)
            {
                ref C3WeaponMountBlob weapon = ref C3CombatDefinitions.WeaponAtPhysical(ref unit, index);
                answer.Add(new C3ScriptWeaponAnimation
                {
                    Slot = weapon.SourceSlot, Interval = weapon.AnimationIntervalMilliseconds, Charge = weapon.ChargeIntervalMilliseconds
                });
            }
            return answer;
        }
    }
}
