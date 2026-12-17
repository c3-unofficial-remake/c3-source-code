// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

namespace C3Gameplay
{
    // Arrow and bullet hits: the chance one is a headshot, the most damage a
    // headshot adds, and the damage a hit loses against moving light cavalry.
    public struct C3HitRules
    {
        public float HeadshotChance;
        public int HeadshotDamage;
        public int MovingCavalryPenalty;
    }

    // The gameplay data's combat rules, as Burst reads them off the
    // definitions' catalog (rules).
    public struct C3CombatRules
    {
        // The melee reach, which also splits melee from ranged searchers.
        public float MeleeAttackRadius;
        // How far a melee guard searches.
        public float MeleeGuardSearchRadius;
        // How far from a gone target the next one may stand.
        public float VictimAtTargetRadius;
        // How long a unit stands still before it steps back.
        public float RunAwayDelaySeconds;
        // The most a moving ranged scan or a cross-region reach shrinks by.
        public float AttackRadiusDispersion;
        // How long a near captor holds a captive's shots.
        public float BlockedShotSeconds;
        // The material bits of a definition's mask.
        public int BodyMaterial;
        public int BuildingMaterial;
        public int WoodMaterial;
        public int IronMaterial;
    }

    // The formation limits a move sets: the most angle and distance
    // between groups before they line up instead, a line's width and the
    // shift between its rows.
    public struct C3FormationBrush
    {
        public float MaxGroupsAngle;
        public float MaxGroupsDistance;
        public float MaxLineWidth;
        public float RowShift;
    }

    // Where a building may stand: the most its footprint's ground may
    // rise, the navigation cells it keeps clear of other obstacles, how near
    // a unit, a stone, food or a deposit refuses a footprint cell (a stone
    // apart for a mine's), and how far from a port its water point lies at
    // least.
    public struct C3PlacementRules
    {
        public float MaximumHeightDelta;
        public int BuildingClearanceCells;
        public float UnitClearance;
        public float StoneClearance;
        public float MineStoneClearance;
        public float FoodClearance;
        public float DepositClearance;
        public float PortPointMinimumDistance;
    }

    // How long a corpse or ruin stands in each death stage, in seconds.
    public struct C3DeathRules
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
        // A slow-dying building starts burning down at these hit points less
        // up to a random range, and loses this many a second.
        public int SlowDeathHitPoints;
        public int SlowDeathRandomRange;
        public int SlowDeathHitPointsPerSecond;
    }
}
