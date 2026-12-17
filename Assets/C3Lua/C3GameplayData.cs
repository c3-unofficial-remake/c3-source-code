// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Gameplay;
using C3Lua;

namespace C3World
{
    // The gameplay data as the Lua stage hands it over (builtin
    // loader/gameplay/main.luau): one definition per
    // thing, made of blocks, and a nation holding its own rows. A block a
    // definition lacks is null; a list it lacks is empty, never null. A
    // C3Ref names a row of another list.
    [C3LuaRecord(Columns = true, Sdk = "data bot")]
    internal struct C3GameplayData
    {
        public C3ObjectDefinition[] Objects;
        public C3NationDefinition[] Nations;
        public C3WeaponDefinition[] Weapons;
        public C3ProjectileDefinition[] Projectiles;
        public C3FormationDefinition[] Formations;
        public C3SoundCueDefinition[] SoundCues;
        public C3StartDefinition[] Starts;
        public C3MatchPresetData Presets;
        public C3GameRules Rules;
        public C3VanillaMapTags VanillaMap;
        public C3SceneryYieldDefinition[] SceneryYields;
        public C3DepositDefinition[] Deposits;
        public C3SceneryRules Scenery;
        public C3AnimationNames Animations;
        public C3InterfaceRules Interface;
    }

    // What scenery's names say beyond what it yields (C3Scenery): the name
    // fragments a winter map leaves out and those only a desert map shows,
    // the names the editor's palettes hide, and a sown field's material at
    // each growth stage (C3FieldVisualStage) with its winter look's suffix.
    [C3LuaRecord(Columns = true)]
    internal struct C3SceneryRules
    {
        public string[] WinterDropped;
        public string[] DesertOnly;
        public string[] Hidden;
        public string[] FieldLooks;
        public string WinterLook;
    }

    // A mine's deposit by its model: what it yields, the model a desert map
    // stands instead, and the generator's patterns that cut the ground
    // under each look.
    [C3LuaRecord(Columns = true)]
    internal struct C3DepositDefinition
    {
        public string Model;
        public C3ResourceKind Resource;
        public string DesertModel;
        public string[] Patterns;
        public string[] DesertPatterns;
    }

    // What a scenery object yields when gathered, by its name: its base name,
    // and its file's where the two differ.
    [C3LuaRecord(Columns = true)]
    internal struct C3SceneryYieldDefinition
    {
        public string Name;
        public C3ResourceKind Resource;
    }

    // A unit, a building or a ship. Id names it among definitions; Alias is
    // the name a nation's roster knows it by, which balance variants share.
    [C3LuaRecord(Columns = true)]
    internal struct C3ObjectDefinition
    {
        public string Id;
        public string Alias;
        // The data package that defined it; the loader fills it in.
        public string Package;
        public C3GameplayMovementClassification Kind;
        public C3ObjectUsage Usage;
        public C3ObjectMedium Medium;
        public float Radius;
        public int Vision;
        public int Materials;
        public int AiForce;
        public C3HealthBlock Health;
        public C3EconomyBlock Economy;
        public C3DeathBlock Death;
        public C3CaptureBlock Capture;
        public C3CombatBlock Combat;
        public C3MoverBlock? Mover;
        public C3BuildingBlock? Building;
        public C3MineBlock? Mine;
        public C3ShipBlock? Ship;
        public C3TransportBlock? Transport;
        public C3FishingBlock? Fishing;
        public C3ArtilleryBlock? Artillery;
        public C3ObjectSounds Sounds;
        // The HUD material its icon is.
        public string Icon;

        // A gate is a wall, and a wall a building.
        public readonly bool IsGate => Kind == C3GameplayMovementClassification.Gate;
        public readonly bool IsWall => Kind is C3GameplayMovementClassification.Wall or C3GameplayMovementClassification.Gate;
        public readonly bool IsBuilding => IsWall || Kind == C3GameplayMovementClassification.Building;
    }

    // The cues it plays: walking (loaded, carrying stone), selected, dying,
    // built, a research in it done, and its work as a worker.
    [C3LuaRecord(Columns = true)]
    internal struct C3ObjectSounds
    {
        public C3Ref<C3SoundCueDefinition> Walk;
        public C3Ref<C3SoundCueDefinition> WalkLoaded;
        public C3Ref<C3SoundCueDefinition> Select;
        public C3Ref<C3SoundCueDefinition> Death;
        public C3Ref<C3SoundCueDefinition> Built;
        public C3Ref<C3SoundCueDefinition> Researched;
        public C3Ref<C3SoundCueDefinition> Construct;
        public C3Ref<C3SoundCueDefinition> GatherStone;
        public C3Ref<C3SoundCueDefinition> GatherWood;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3HealthBlock
    {
        public int HitPoints;
        public int Shield;
        public C3Protection[] Protection;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3Protection
    {
        public C3WeaponKind Kind;
        public int Value;
    }

    // A resource list names the resources it has an amount of.
    [C3LuaRecord(Columns = true)]
    internal struct C3ResourceAmount
    {
        public C3ResourceKind Resource;
        public int Value;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3EconomyBlock
    {
        public float BuildTime;
        // The percent each next one costs of the one before.
        public float CostGrowth;
        public int Score;
        public bool Available;
        public bool Mercenary;
        public bool NoHunger;
        // Another definition whose count in the same nation adds to this
        // one's for its cost growth.
        public C3Ref<C3ObjectDefinition> SharesPriceCountWith;
        public C3ResourceAmount[] Price;
        public C3ResourceAmount[] Upkeep;
        public C3ResourceAmount[] Produces;
        // A left click orders one, even where the player's setting repeats
        // production on a left click.
        public bool NoRepeatOnClick;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3DeathBlock
    {
        public float ExplosionRadius;
        public C3ExplosionMedium ExplosionMedium;
        public bool Slow;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3CaptureBlock
    {
        public bool Capturable;
        public bool Captures;
        public bool Protects;
    }

    // Without an enabled mount a definition does not fight.
    [C3LuaRecord(Columns = true)]
    internal struct C3CombatBlock
    {
        public float SearchRadius;
        public int Targets;
        public bool NeedsGold;
        // May take a player's attack-point order.
        public bool AttackPoint;
        public bool CheckBuildingTargetLineOfFire;
        public float TurnRate;
        public C3WeaponMount[] Mounts;
        public C3ShotPoint[] ShotPoints;
    }

    // Where a shot leaves the object, facing its front; the arc it may
    // turn within and the mount it is for, where it has them.
    [C3LuaRecord(Columns = true)]
    internal struct C3ShotPoint
    {
        public float X;
        public float Y;
        public float Z;
        public float? MinimumAngle;
        public float? MaximumAngle;
        public int? Slot;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3GroundPoint
    {
        public float X;
        public float Z;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3Point
    {
        public float X;
        public float Y;
        public float Z;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3WeaponMount
    {
        public int Slot;
        public bool Enabled;
        public C3Ref<C3WeaponDefinition> Weapon;
        // The cue a melee blow of it plays.
        public C3Ref<C3SoundCueDefinition> Blow;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3MoverBlock
    {
        public float WalkAnimationRate;
        public bool Fast;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3BuildingBlock
    {
        public int Housing;
        public bool Rally;
        public bool Market;
        // By artillery type.
        public int[] ArtilleryCapacity;
        // Where builders stand, where what it trains or holds comes out,
        // and where carriers bring resources.
        public C3GroundPoint[] BuilderPoints;
        public C3Point[] Exits;
        public C3GroundPoint? DeliveryPoint;
        public C3SiteDecal? Decal;
        public C3GateDoor? Door;
        // The resources carriers deliver to it.
        public C3ResourceKind[] Accepts;
    }

    // The door a gate opens, a building of its own, and the gate's sprites
    // it stands in.
    [C3LuaRecord(Columns = true)]
    internal struct C3GateDoor
    {
        public string Name;
        public C3GateSprite[] Sprites;
    }

    // A gate's sprite by its object name, and the door's roll in it.
    [C3LuaRecord(Columns = true)]
    internal struct C3GateSprite
    {
        public string Name;
        public float Roll;
    }

    // The ground mark under a building.
    [C3LuaRecord(Columns = true)]
    internal struct C3SiteDecal
    {
        // The decal's name in the decal library.
        public string Name;
        public float Scale;
        public float OffsetX;
        public float OffsetY;
        public float Angle;
    }

    // A mine holds workers and yields one resource.
    [C3LuaRecord(Columns = true)]
    internal struct C3MineBlock
    {
        public C3ResourceKind Resource;
        public int Output;
        public int Capacity;
        public float ExitDelay;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3ShipBlock
    {
        public bool FiresLeft;
        public bool FiresRight;
        public bool FiresBack;
        // The box the hull fills, for picking and for shots it blocks.
        public C3Box? Hull;
        // How it pushes and is pushed, as factors of a land unit's.
        public C3ShipInertia Inertia;
        public float DummyHeight;
        // The objects that sail with the hull: sails, oars and flags.
        public C3ShipChild[] Children;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3Box
    {
        public float MinimumX;
        public float MinimumY;
        public float MinimumZ;
        public float MaximumX;
        public float MaximumY;
        public float MaximumZ;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3ShipInertia
    {
        public float Radius;
        public float Mass;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3ShipChild
    {
        public string Name;
        // Where a flag flies, in the hull's model.
        public C3FlagOffset? FlagOffset;
        // The ladder a transport lowers when it lands.
        public bool Ladder;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3FlagOffset
    {
        public float Y;
        public float Z;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3TransportBlock
    {
        public int Capacity;
        public float ExitDelay;
        // Where it lands what it carries.
        public C3Point[] Exits;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3FishingBlock
    {
        public int Rate;
        public int Load;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3ArtilleryBlock
    {
        public int Type;
        // The children it rolls on as it moves.
        public C3ArtilleryWheel[] Wheels;
    }

    // A wheel child: where it sits in the gun's model, in the original's
    // axes, and the radius it rolls with.
    [C3LuaRecord(Columns = true)]
    internal struct C3ArtilleryWheel
    {
        public string Name;
        public float X;
        public float Y;
        public float Z;
        public float Radius;
    }

    // A nation with its roster and editor palette, both in their order.
    // EditorSide is the side of a new editor map it plays, from 0; side 0's
    // nation is the one a map without players gives its one side.
    [C3LuaRecord(Columns = true)]
    internal struct C3NationDefinition
    {
        public string Id;
        public string Package;
        // Whether a match may be played as it.
        public bool Playable;
        public int? EditorSide;
        public C3NationMember[] Members;
        public C3PaletteEntry[] Palette;
        public C3ResearchDefinition[] Research;
        public C3Recruitment[] Recruitment;
        // The text key naming it where the original's units table names no
        // such nation; null names it by that table.
        public string? Label;
        // The sound its national music plays.
        public string? Music;
    }

    // A definition in a nation's roster under its alias, with what it
    // builds, the research it offers, in menu order, and what having it
    // requires. The nation's other rows name its members.
    [C3LuaRecord(Columns = true)]
    internal struct C3NationMember
    {
        public string Id;
        public C3Ref<C3ObjectDefinition> Object;
        public bool Enabled;
        public int AiRole;
        public C3BuildOption[] Builds;
        public C3Ref<C3ResearchDefinition>[] Hosts;
        public C3Requirement[] Requires;
        public C3MemberLimit? Limit;
        // The cues a move order plays for it, alone and in a squad.
        public C3Ref<C3SoundCueDefinition>[] Voices;
        public C3Ref<C3SoundCueDefinition>[] SquadVoices;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3BuildOption
    {
        public C3Ref<C3NationMember> Product;
        public int X;
        public int Y;
    }

    // A member of the nation or a research of it: exactly one is set.
    [C3LuaRecord(Columns = true)]
    internal struct C3Requirement
    {
        public C3Ref<C3NationMember> Member;
        public C3Ref<C3ResearchDefinition> Research;
    }

    // The members of one group share its count.
    [C3LuaRecord(Columns = true)]
    internal struct C3MemberLimit
    {
        public string Group;
        public int Count;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3PaletteEntry
    {
        public C3Ref<C3NationMember> Member;
        public C3EditorPaletteCategory Category;
    }

    // Targets, WeaponKinds and PricePercents are what the effect applies
    // to, as its type reads them.
    [C3LuaRecord(Columns = true)]
    internal struct C3ResearchDefinition
    {
        public string Id;
        public bool Enabled;
        public bool Individual;
        public bool Private;
        public bool Century;
        public int Level;
        public int Branch;
        public int X;
        public int Y;
        public float Duration;
        public C3UpgradeEffectType Effect;
        public float Value;
        public int Tooltip;
        public C3ResourceAmount[] Price;
        public C3Ref<C3NationMember>[] Targets;
        public C3WeaponKind[] WeaponKinds;
        public C3ResourceAmount[] PricePercents;
        public C3Ref<C3ResearchDefinition>[] Activates;
        public C3Requirement[] Requires;
        // The HUD material its icon is.
        public string Icon;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3Recruitment
    {
        public C3Ref<C3ObjectDefinition> Officer;
        public C3Ref<C3ObjectDefinition> Drummer;
        public C3Ref<C3ObjectDefinition>[] Units;
        public C3FormationSet[] Formations;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3FormationSet
    {
        public C3Ref<C3FormationDefinition>[] Shapes;
    }

    // A weapon mounts share.
    [C3LuaRecord(Columns = true)]
    internal struct C3WeaponDefinition
    {
        public string Id;
        public C3WeaponKind Kind;
        public int Damage;
        public float MinimumRange;
        public float MaximumRange;
        public float AddedRange;
        public float DetectMinimum;
        public float DetectMaximum;
        public float Pause;
        public float Dispersion;
        public int Targets;
        public int Volley;
        public string ShotEffect;
        public C3ResourceAmount[] Cost;
        public C3Ref<C3ProjectileDefinition> Projectile;
        // A weapon of no kind that still hits: its blows meet the protection
        // no definition sets. Any other weapon that hits has a kind.
        public bool Kindless;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3ProjectileDefinition
    {
        public string Id;
        public C3ProjectilePropagation Propagation;
        public int Damage;
        public float Radius;
        public float Gravity;
        public float Angle;
        public float Speed;
        public float Time;
        public bool OwnerDamage;
        public bool OwnerPoints;
        public bool OwnerEffect;
        public bool Collides;
        public bool SparesFriendlyBuildings;
        public bool Rotates;
        public C3Ref<C3SoundCueDefinition> Sound;
        public float OffscreenSkipChance;
        public string Model;
        public string Effect;
        public string Trail;
        // The scorch decals it leaves, one picked at random.
        public string[] ExplosionDecals;
        public C3ProjectileBurst Children;
        public C3ProjectileBurst[] Explosions;
        public C3Ref<C3ProjectileDefinition>[] Sync;
    }

    // The projectiles one bursts into, a repeat weighting the pick; Medium
    // is what an explosion's burst is for.
    [C3LuaRecord(Columns = true)]
    internal struct C3ProjectileBurst
    {
        public C3ExplosionMedium Medium;
        public int Minimum;
        public int Maximum;
        public C3Ref<C3ProjectileDefinition>[] Of;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3FormationDefinition
    {
        public string Id;
        public int Symmetry;
        public int BonusDamage;
        public int BonusShield;
        public int BonusDamageHold;
        public int BonusShieldHold;
        public int Width;
        public int Height;
        public C3FormationCell[] Cells;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3FormationCell
    {
        public int Row;
        public int Column;
        public bool Officer;
    }

    // A cue plays one of its variants, a repeat weighting the pick. A world
    // request is heard within Loudness * 1.25; footsteps start from
    // FootstepVolume of full, full when unset.
    [C3LuaRecord(Columns = true)]
    internal struct C3SoundCueDefinition
    {
        public string Id;
        public float Loudness;
        public float? FootstepVolume;
        public string[] Variants;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3GameRules
    {
        public C3MarketBounds[] Market;
        public double MarketTradeWeight;
        public C3ExplosionRules Explosions;
        public C3PlayerColor[] PlayerColors;
        public float AlarmInterval;
        public C3GatheringRow[] Gathering;
        // The workers a resource takes, and heads for, when a worker names
        // no kind.
        public int GatheringWorkers;
        public int GatheringTargeters;
        // The food a unit eats on top of its own upkeep.
        public int FoodPerUnit;
        public int FieldHitPoints;
        public C3SowingRules Sowing;
        // A felled tree's stumps, in the order their roll takes them.
        public C3StumpRow[] Stumps;
        public float CaptureRadius;
        public float ProtectionRadius;
        public float BlockShotRadius;
        // The least captors that overwhelm one, two, ... protectors.
        public int[] OverwhelmingCaptors;
        // The chance a captured building, or a unit by usage, changes sides
        // rather than dies.
        public float BuildingCaptureKeepChance;
        public C3CaptureKeepRow[] CaptureKeepChances;
        public int ExpensiveCannonsFactor;
        public int ExpensiveMercenariesFactor;
        // The most cost growth multiplies a mercenary's, and anything else's, price by.
        public double MercenaryPriceCap;
        public double PriceCap;
        // Seconds of build time a builder's hit adds, and hit points a repairer's.
        public float ProgressPerConstructHit;
        // The build time a hit adds before the original's frame difference;
        // the selection panel shows a building's time in its units.
        public float ConstructHitBuildTime;
        public int RepairHitPoints;
        public float SquadHoldSeconds;
        // A squad below this share of its formation's units breaks up.
        public float SquadDismissShare;
        public float HeadshotChance;
        // A headshot adds up to this damage.
        public int HeadshotDamage;
        // Damage an arrow or bullet loses against moving light cavalry.
        public int MovingCavalryPenalty;
        public C3BridgeData Bridge;
        public C3BalloonRules Balloon;
        // The super-mortar's weapon by the mortars rule's value.
        public C3MortarRuleRow[] Mortars;
        // The famine and mutiny odds by the shortages rule's value.
        public C3ShortageOddsRow[] ShortageOdds;
        // When a gun holds its shot for the friends it would hit.
        public C3FriendlyFireRules FriendlyFire;

        // Combat: the melee reach, a melee guard's search, how far from a
        // gone target the next may stand, the stand before stepping back,
        // the most a ranged scan disperses, how long a near captor holds a
        // captive's shots, and the material bits a mask holds.
        public float MeleeAttackRadius;
        public float MeleeGuardSearchRadius;
        public float VictimAtTargetRadius;
        public float RunAwayDelay;
        public float AttackRadiusDispersion;
        public float BlockedShotSeconds;
        public int BodyMaterial;
        public int BuildingMaterial;
        public int WoodMaterial;
        public int IronMaterial;
        // How far an officer recruits free troops.
        public float OfficerSearchRadius;
        public C3DeathTimes Death;
        // The fleet and the players: a ferry's ladder opening, how often a
        // ship looks for the shore, a ship under construction's roll in
        // degrees, the player existence check, and how far a fishing boat
        // roams and how near its port it unloads.
        public float TransportOpenSeconds;
        public float ShipAshoreCheckSeconds;
        public float ShipConstructionRoll;
        public float PlayerCheckSeconds;
        public float FishingRoamRadius;
        public float FishingUnloadDistance;
        // Economy: the food an infinite order keeps in reserve, the AI role
        // of a market, the share of its gap a market cost recovers a second
        // and the divisor of mines' raw income.
        public int InfiniteOrderFoodReserve;
        public int MarketAiRole;
        public double MarketRecoveryPerSecond;
        public int ResourceIncomeDivisor;
        // The food or gold under which a player hears it runs low, and how
        // long a unit that could not pay for a shot waits.
        public int LowResourceNotice;
        public float UnpaidShotWaitSeconds;
        // The formation limits a move on land or water sets.
        public C3FormationMoveBrush LandMoveBrush;
        public C3FormationMoveBrush WaterMoveBrush;
        // How near a broken wall piece takes the others down, and how near
        // a gate's centre no other wall may stand.
        public float WallBreachRadius;
        public float GateNeighborRadius;
        public C3PlacementArguments Placement;
        // The nation the mercenary player is of.
        public string MercenaryNation;
        // A definition's fog sight radius: floor(base + per level * vision).
        public float VisionBase;
        public float VisionPerLevel;
        // A land unit's collision radius, which a ship's inertia scales.
        public float UnitCollisionRadius;
    }

    // What the original's building placement test takes: how far a building
    // keeps clear of other obstacles, the radius a unit and a resource
    // refuse round them, a stone's and food's margin on top, a deposit's
    // radius, the most a footprint's ground may rise, and how far from a
    // port its water point lies at least.
    [C3LuaRecord(Columns = true)]
    internal struct C3PlacementArguments
    {
        public float BuildingClearance;
        public float UnitRadius;
        public float ResourceRadius;
        public float StoneMargin;
        public float FoodMargin;
        public float DepositRadius;
        public float HeightDelta;
        public float PortPointMinimumDistance;
    }

    // The most angle and distance between moving groups before they line
    // up instead, a line's width and the shift between its rows.
    [C3LuaRecord(Columns = true)]
    internal struct C3FormationMoveBrush
    {
        public float MaxGroupsAngle;
        public float MaxGroupsDistance;
        public float MaxLineWidth;
        public float RowShift;
    }

    // How long a unit, ship or building stands in each death stage, in
    // seconds, and a slow-dying building's burn: the hit points it starts
    // at less up to a random range, and how many it loses a second.
    [C3LuaRecord(Columns = true)]
    internal struct C3DeathTimes
    {
        public float UnitSettle;
        public float UnitFade;
        public float UnitSink;
        public float ArtillerySink;
        public float UnitFinalFade;
        public float ShipSettle;
        public float ShipFade;
        public float ShipSink;
        public float ShipFinalFade;
        public float BuildingFirst;
        public float BuildingSecond;
        public int SlowDeathHitPoints;
        public int SlowDeathRandomRange;
        public int SlowDeathHitPointsPerSecond;
    }

    // A canister or cannonball shot goes while the enemies it would hit
    // number at least EnemyShare times its friends. A canister counts round
    // each sample along its line, weighted by the shooter's usage's
    // weights where it has them; a cannonball round its target, as far as
    // its dispersion spreads plus the usage's margin, else ExplosionMargin.
    [C3LuaRecord(Columns = true)]
    internal struct C3FriendlyFireRules
    {
        public int EnemyShare;
        public C3CanisterSampleRow[] CanisterSamples;
        public C3UsageWeightsRow[] CanisterWeights;
        public float ExplosionMargin;
        public C3UsageMarginRow[] ExplosionMargins;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3CanisterSampleRow
    {
        public float Radius;
        public float Distance;
        public int Weight;
    }

    // A usage's weight for each canister sample, in the samples' order.
    [C3LuaRecord(Columns = true)]
    internal struct C3UsageWeightsRow
    {
        public C3ObjectUsage Usage;
        public int[] Weights;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3UsageMarginRow
    {
        public C3ObjectUsage Usage;
        public float Margin;
    }

    // A shortages rule value's (the rule's text) chances, out of the 32768
    // of the original's random roll, that one state pass of a unit starves
    // it in a famine or turns a mercenary in a mutiny.
    [C3LuaRecord(Columns = true)]
    internal struct C3ShortageOddsRow
    {
        public string Rule;
        public int Famine;
        public int Mutiny;
    }

    // The original's bridge: the pieces it lays in a line, a start piece,
    // spans and an end piece, the pieces turned a quarter that maps hold,
    // where it lays them and how its pieces' walkway runs.
    [C3LuaRecord(Columns = true)]
    internal struct C3BridgeData
    {
        // The name its text is under.
        public string Name;
        public string StartPiece;
        // The spans it lays, one at random each.
        public string[] SpanPieces;
        public string EndPiece;
        public C3BridgeTurnedPiece[] Turned;
        // The size it lays the pieces at, as a factor of their own.
        public float Scale;
        // How far apart it lays the spans, and the start and end pieces
        // from the spans' ends, at the pieces' own size.
        public float Span;
        public float EndOffset;
        // The pieces' height over the ground at the pieces' own size.
        public float Height;
        // The walkway of the pieces' collider, at their own size: its height
        // over the pieces, its half width, and a ramp's knee, foot and pad as
        // distances from the deck, the foot's depth under the pieces in model
        // units, the share of the drop the ramp falls by its knee, and the
        // model scale the depth is in.
        public float Walkway;
        public float HalfWidth;
        public float Knee;
        public float Foot;
        public float Pad;
        public float FootDepth;
        public float KneeShare;
        public float ModelScale;
    }

    // A piece turned a quarter, which plays the piece it is a turn of.
    [C3LuaRecord(Columns = true)]
    internal struct C3BridgeTurnedPiece
    {
        public string Name;
        public string Of;
    }

    // The balloon an academy's research launches: the object, by kind and
    // name, and where it goes. Each try steps AngleStep degrees round the
    // academy and RingStep out from its bounds; after DriftAfter tries the
    // spot also drifts RingStep along both axes a try; after Tries it gives
    // up at GiveUpAngle without the drift. A spot is free where a square of
    // ProbeSize units clears.
    [C3LuaRecord(Columns = true)]
    internal struct C3BalloonRules
    {
        public string Object;
        public float RingStep;
        public float AngleStep;
        public int DriftAfter;
        public int Tries;
        public float GiveUpAngle;
        public float ProbeSize;
    }

    // What a mortars rule value (the rule's text, "stronger" or "weaker")
    // makes of the super-mortar's first weapon: its damage, its pause in
    // authored frames, its dispersion and what a shot costs.
    [C3LuaRecord(Columns = true)]
    internal struct C3MortarRuleRow
    {
        public string Rule;
        public int Damage;
        public float PauseFrames;
        public float Dispersion;
        public C3ResourceAmount[] ShotCost;
    }

    // One resource's gathering: the hits a load takes, what it delivers,
    // the workers extracting it at once, how near they stand, the workers
    // heading for it at once, and what one starts with.
    [C3LuaRecord(Columns = true)]
    internal struct C3GatheringRow
    {
        public C3ResourceKind Resource;
        public int Hits;
        public int Portion;
        public int Workers;
        public float WorkRadius;
        public int Targeters;
        public C3AmountBandRow[] Amounts;
    }

    // A band of a resource's initial amount (C3AmountBand): a roll above
    // Above, any roll where unset, the first band taking it, gives
    // floor(Base * (1 + u * Spread) + roll * (PerRoll + u * PerRollSpread))
    // for a second uniform draw u.
    [C3LuaRecord(Columns = true)]
    internal struct C3AmountBandRow
    {
        public float? Above;
        public float Base;
        public float Spread;
        public float PerRoll;
        public float PerRollSpread;
    }

    // How a mill sows (C3SowingRule): the field it sows, by its model,
    // its rows each way, their step, a field's yaw in the game's axes, and
    // the seconds of each growth stage and of a reaped field's rest.
    [C3LuaRecord(Columns = true)]
    internal struct C3SowingRules
    {
        public string Field;
        public int Rows;
        public float Spacing;
        public float Yaw;
        public float StageSeconds;
        public float RegrowSeconds;
    }

    // A felled tree's stump (C3Stump): the original's number, the scenery
    // model drawing it, the mesh a map saves, the roll above which it falls
    // (any where unset), and its size's rescale.
    [C3LuaRecord(Columns = true)]
    internal struct C3StumpRow
    {
        public int Number;
        public string Model;
        public string Mesh;
        public float? Above;
        public float MinimumScale;
        public float ScaleSpread;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3CaptureKeepRow
    {
        public C3ObjectUsage Usage;
        public float Chance;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3MarketBounds
    {
        public C3ResourceKind Resource;
        public double BuyMinimum;
        public double BuyDefault;
        public double BuyMaximum;
        public double SellMinimum;
        public double SellDefault;
        public double SellMaximum;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3ExplosionRules
    {
        public int MaximumSimulatedPoints;
        public float FragmentMinimumSeconds;
        public float FragmentMaximumSeconds;
        public float FragmentMaximumDistance;
        public float FragmentMean;
        public float FragmentStandardDeviation;
        public float FragmentGaussianClamp;
        public float TargetLimitRadius;
        public float DeathCellChance;
        public float CellSize;
        public float QuarterOffset;
        public float QuarterStride;
        public float DeathBaseHeight;
        public float DeathHeightOffset;
        public float DeathHeightScale;
        public float DeathDepthHeightScale;
        public int ShipEmissionCount;
        public float ShipOffset;
        public float ShipSpread;
        public float ShipHeight;
        public C3Ref<C3ProjectileDefinition>[] BuildingDebris;
        public C3Ref<C3ProjectileDefinition>[] ShipDebris;
        // The effect a building or ship flashes with as it blows up.
        public string DeathFlash;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3PlayerColor
    {
        public float Red;
        public float Green;
        public float Blue;
        // The locale key of the colour's name; empty where content names none.
        public string Name;
    }

    // What one start option, by the id of its row in the presets, gives
    // every player, and what it places for the nations of each layout.
    // Research names what every player starts with researched, by its id
    // in the player's nation, with or without the nation's prefix.
    [C3LuaRecord(Columns = true)]
    internal struct C3StartDefinition
    {
        public string Option;
        public C3ResourceAmount[] Grants;
        public C3StartLayout[] Layouts;
        public string[] Research;
    }

    // The values a preset match rule may take (C3MatchPresets), each list
    // in the order the lobby offers it. A row's id is what the rules carry;
    // Default marks the one row of a rule the rules take when they name none.
    [C3LuaRecord(Columns = true)]
    internal struct C3MatchPresetData
    {
        public C3StartPresetRow[] StartOptions;
        public C3ResourcePresetRow[] Resources;
        public C3DurationPresetRow[] PeaceTimes;
        public C3DurationPresetRow[] TimeLimits;
        public C3PopulationPresetRow[] PopulationLimits;
        public C3SpeedPresetRow[] Speeds;
        // The content presets (C3MatchContentPreset): what each of the
        // original's options that only ban takes away, objects by alias and
        // research by id within a nation, for every nation.
        public C3ContentPresetRow[] Content;
        // The rule selects whose values may be bans (C3ContentSelects), in
        // the order they claim bans, each value in the order the lobby offers
        // it, with the content presets it bans.
        public C3ContentSelectRow[] ContentSelects;
        // Where the peasants a start point gets stand (C3StartPeasants).
        public C3StartPeasantsRow StartPeasants;
    }

    // Count peasants in rows of three, Spacing apart, each nudged by up to
    // half of Jitter either way.
    [C3LuaRecord(Columns = true)]
    internal struct C3StartPeasantsRow
    {
        public int Count;
        public float Spacing;
        public float Jitter;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3ContentPresetRow
    {
        // Its label's localization key, which also names it.
        public string Key;
        public string[] Objects;
        public string[] Research;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3ContentSelectRow
    {
        public string Key;
        public string Label;
        public C3ContentSelectValueRow[] Values;
    }

    // A value of a select: a rule's own value, or with Bans the content
    // presets, by key, that it stands for.
    [C3LuaRecord(Columns = true)]
    internal struct C3ContentSelectValueRow
    {
        public string Id;
        public string Label;
        public string[] Bans;
    }

    // A map generator (C3Generator) as host/gen/compose makes it of what
    // the entries registered, beside its layout and generate functions:
    // its label, the fields it shows with the values it offers, and the
    // limits that hold whatever is picked.
    [C3LuaRecord(Read = true, Sdk = "generator")]
    internal struct C3GeneratorDefinition
    {
        public string Id;
        public string Label;
        public C3SettingFieldRow[] Fields;
        public C3SettingLimitRow[] Limits;
        // The addons whose terrain masks seat more start points than the
        // generator takes without them: a setup past its start points
        // recommends them (C3Generator.MoreStarts).
        public C3GeneratorAddonRow[] MoreStarts;
    }

    // An addon a generator recommends: its id and the name it goes by
    // where it is not installed.
    [C3LuaRecord(Read = true)]
    internal struct C3GeneratorAddonRow
    {
        public string Id;
        public string Name;
    }

    // The numbers a field may take while a value is picked
    // (C3SettingLimit): Field is one of the generator's fields or
    // "start-points", the map's start points.
    [C3LuaRecord(Read = true)]
    internal struct C3SettingLimitRow
    {
        public string Field;
        public int? Minimum;
        public int? Maximum;
    }

    // A field of a generator's settings (C3SettingField): Choices for a
    // choice or a multi-choice, Minimum to Maximum by Step for an integer.
    // Default is the value the settings take when they name none, a
    // multi-choice's picks comma-separated; the first where empty.
    // Random: the game offers Random first among the field's values and
    // draws one of them for a map that takes it.
    [C3LuaRecord(Read = true)]
    internal struct C3SettingFieldRow
    {
        public string Id;
        public string Label;
        public C3SettingKind Kind;
        public C3SettingChoiceRow[] Choices;
        public int Minimum;
        public int Maximum;
        public int Step;
        public string Default;
        public bool Random;
    }

    // Value: the choice's number, which limits compare. NoRandom: the
    // field's Random never draws it. Limits: what other fields may take
    // while it is picked, on top of its generator's.
    [C3LuaRecord(Read = true)]
    internal struct C3SettingChoiceRow
    {
        public string Id;
        public string Label;
        public string LabelValue;
        public float Value;
        public bool NoRandom;
        public C3SettingLimitRow[] Limits;
    }

    // What a generator's resolve makes of map settings (host/gen/compose):
    // each shown field's pick, the start points, each shown field with
    // the values the picks allow, and the counts of start points some
    // picks seat.
    [C3LuaRecord(Read = true)]
    internal struct C3GeneratorResolutionRow
    {
        public C3GeneratorSettingRow[] Settings;
        public int Players;
        public C3ResolvedFieldRow[] Fields;
        public int[] Counts;
    }

    [C3LuaRecord(Read = true)]
    internal struct C3GeneratorSettingRow
    {
        public string Key;
        public string Value;
    }

    [C3LuaRecord(Read = true)]
    internal struct C3ResolvedFieldRow
    {
        public string Id;
        public string[] Values;
    }

    // Peasants: the generator's start-point peasants instead of the starts'.
    [C3LuaRecord(Columns = true)]
    internal struct C3StartPresetRow
    {
        public string Id;
        public string Label;
        public bool Default;
        public bool Peasants;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3ResourcePresetRow
    {
        public string Id;
        public string Label;
        public bool Default;
        public C3ResourcePresetKind Kind;
        public int Amount;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3DurationPresetRow
    {
        public string Id;
        public string Label;
        public bool Default;
        public int Minutes;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3PopulationPresetRow
    {
        public string Id;
        public string Label;
        public string LabelValue;
        public bool Default;
        public int Units;
        public bool NoHousing;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3SpeedPresetRow
    {
        public string Id;
        public string Label;
        public bool Default;
        public float Speed;
    }

    // A letter of the mask is a unit of the legend, a cell apart. Research
    // names what a player of the layout's nations starts with researched
    // on top of the option's own.
    [C3LuaRecord(Columns = true)]
    internal struct C3StartLayout
    {
        public C3Ref<C3NationDefinition>[] Nations;
        public C3StartLegend[] Legend;
        public string[] Mask;
        public string[] Research;
    }

    // The unit by its AI role or its alias, in the player's nation or
    // the one named.
    [C3LuaRecord(Columns = true)]
    internal struct C3StartLegend
    {
        public string Key;
        public int AiRole;
        public C3Ref<C3NationDefinition> Nation;
        public string Object;
    }

    // What only the import of a vanilla map reads: the values its
    // collision layer tags a cell with.
    [C3LuaRecord(Columns = true)]
    internal struct C3VanillaMapTags
    {
        public int BuildingTag;
        public int WallTag;
        public int TerrainTag;
        // Open water, a bridge, the land and water sides of a shore, and
        // the shore band's width in collision cells.
        public int WaterTag;
        public int BridgeTag;
        public int LandBorderTag;
        public int WaterBorderTag;
        public int ShoreBandWidth;
    }

    // The clip names the original's scripts play (by their animation words) and
    // the states its ACLs call back into, by what they are for.
    [C3LuaRecord(Columns = true)]
    internal struct C3AnimationNames
    {
        // The steady walk; every walk cycle's name starts with it.
        public string Walk;
        // A weapon's attack cycle, by the weapon's slot.
        public string[] Attacks;
        // A weapon's death, by the slot of the weapon drawn.
        public string[] Deaths;
        // The clips after which an attack leaves the weapon raised.
        public string[] ReadyStance;
        // The script states an ACL's ExecuteState steps name.
        public string AttackCallback;
        public string AttackEndCallback;
        public string WorkCallback;
        public string ConstructCallback;
        public C3PresentationClips Presentation;
        // A peasant's tool, by the clip it plays: its first child's actor.
        public C3PeasantTool[] PeasantTools;
    }

    // What a unit's presentation plays while it does each thing.
    [C3LuaRecord(Columns = true)]
    internal struct C3PresentationClips
    {
        public C3PresentationRole GatheringWood;
        public C3PresentationRole GatheringStone;
        public C3PresentationRole GatheringFood;
        public C3PresentationRole WalkingWithWood;
        public C3PresentationRole WalkingWithFood;
        public C3PresentationRole WalkingWithStone;
        public C3PresentationRole IdleWithWood;
        public C3PresentationRole IdleWithFood;
        public C3PresentationRole IdleWithStone;
        public C3PresentationRole Attacking;
        public C3PresentationRole Building;
        public C3PresentationRole Dead;
    }

    // Plays: the clip the original plays. Clips: the ones tried in order on
    // an actor, a prefix matching its first clip that starts so; none
    // there, a walk plays the actor's movement and anything else its idle.
    [C3LuaRecord(Columns = true)]
    internal struct C3PresentationRole
    {
        public string Plays;
        public C3ClipChoice[] Clips;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3ClipChoice
    {
        public string Name;
        public bool Prefix;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3PeasantTool
    {
        public string Clip;
        public int Actor;
    }

    // How the selection panel shows the data's kinds.
    [C3LuaRecord(Columns = true)]
    internal struct C3InterfaceRules
    {
        // The weapon kinds the panel shows, those it shows protection
        // against first, in its order.
        public C3WeaponKindLook[] WeaponKinds;
        // The text key of a depot's limit of each artillery type, by type.
        public string[] ArtilleryLimits;
        // The usages whose squads take a horse squad's formation buttons.
        public C3ObjectUsage[] HorseUsages;
        // A squad's formation buttons, by the kind of formation.
        public C3FormationButtons[] FormationButtons;
        // The resources in the resource panel's order.
        public C3ResourceLook[] Resources;
    }

    // A resource as the panels show it: its word (the panels' style and
    // hint names), its name's text key, its icon, the HUD's marker and the
    // resource panel's hint, with its second line where it has one.
    [C3LuaRecord(Columns = true)]
    internal struct C3ResourceLook
    {
        public C3ResourceKind Resource;
        public string Name;
        public string Label;
        public string Icon;
        public string Marker;
        public string Hint;
        public string? HintMore;
    }

    // A weapon kind's damage icon and hint and, for the kinds the panel
    // shows protection against, its protection icon and hint.
    [C3LuaRecord(Columns = true)]
    internal struct C3WeaponKindLook
    {
        public C3WeaponKind Kind;
        public string DamageIcon;
        public string? DamageHint;
        public string? ProtectionIcon;
        public string? ProtectionHint;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3FormationButtons
    {
        public string Hotkey;
        public C3FormationButtonLook Foot;
        public C3FormationButtonLook Horse;
    }

    // A formation button: its row in the panel's column, its title's text
    // key and its icon.
    [C3LuaRecord(Columns = true)]
    internal struct C3FormationButtonLook
    {
        public int Row;
        public string Title;
        public string Icon;
    }
}
