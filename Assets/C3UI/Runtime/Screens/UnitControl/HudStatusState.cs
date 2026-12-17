// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

namespace C3UI.Screens.UnitControl
{
    public readonly struct HudStatusState
    {
        public HudStatusState(int population, int housing, int idlePeasants, int idleMines,
            int woodGatherers, int foodGatherers, int stoneGatherers,
            int goldGatherers, int ironGatherers, int coalGatherers, int gameSeconds,
            int? pingMilliseconds = null, string? tickStatistics = null,
            int goldConsumers = 0, int ironConsumers = 0, int coalConsumers = 0)
        {
            Population = population;
            Housing = housing;
            IdlePeasants = idlePeasants;
            IdleMines = idleMines;
            WoodGatherers = woodGatherers;
            FoodGatherers = foodGatherers;
            StoneGatherers = stoneGatherers;
            GoldGatherers = goldGatherers;
            IronGatherers = ironGatherers;
            CoalGatherers = coalGatherers;
            GameSeconds = gameSeconds;
            PingMilliseconds = pingMilliseconds;
            TickStatistics = tickStatistics;
            GoldConsumers = goldConsumers;
            IronConsumers = ironConsumers;
            CoalConsumers = coalConsumers;
        }

        public int Population { get; }
        public int Housing { get; }
        public int IdlePeasants { get; }
        public int IdleMines { get; }
        public int WoodGatherers { get; }
        public int FoodGatherers { get; }
        public int StoneGatherers { get; }
        public int GoldGatherers { get; }
        public int IronGatherers { get; }
        public int CoalGatherers { get; }
        // The upkeep of gold, iron and coal in gatherers' worth, as the
        // original shows it.
        public int GoldConsumers { get; }
        public int IronConsumers { get; }
        public int CoalConsumers { get; }
        public int GameSeconds { get; }
        // The round trip to the server; null without a network link.
        public int? PingMilliseconds { get; }
        public string? TickStatistics { get; }
    }
}
