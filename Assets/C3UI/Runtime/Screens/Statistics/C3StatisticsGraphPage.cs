// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

namespace C3UI.Screens.Statistics
{
    // A timeline tab: the chart with its upgrade tracks. The resource graphs
    // draw resource metrics only, one country's six or the countries' one.
    internal sealed class C3StatisticsGraphPage : C3StatisticsPage
    {
        private readonly C3StatisticsGraph graph;

        public C3StatisticsGraphPage(C3StatisticsScreen screen, bool resources, bool byResource = false) : base(screen)
        {
            graph = new C3StatisticsGraph(screen, resources, byResource);
            Header.Add(graph.Metric);
            Root.Add(graph.Root);
        }

        public override void Show(C3StatisticsReport report) => graph.Show(report);
    }
}
