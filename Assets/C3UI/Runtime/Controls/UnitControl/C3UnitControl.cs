// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls.UnitControl
{
    /// <summary>
    /// The unit control: the name plate over a 142px body of the info
    /// column (portrait, primary and protection stats), the reload meter and
    /// the command cells, framed by the original's unitpanel artwork. Children go
    /// into the command cells, which wrap every <see cref="Columns"/> cells.
    /// </summary>
    [UxmlElement]
    public partial class C3UnitControl : VisualElement
    {
        public const float Height = 199;
        public const float CellSize = 46;
        // Info column and reload meter left of the commands; the right frame
        // and its shadow right of them.
        public const float InfoWidth = 209 + 11;
        public const float FrameWidth = 10 + 9;
        // The widest stock panel: the academy's research columns.
        public const int MaximumColumns = 12;
        // The original's cMaxControlBtnCount.
        public const int MaximumRosterColumns = 35;
        public const float MaximumWidth = InfoWidth + MaximumColumns * CellSize + FrameWidth;
        // The original's reload meter height inside the 4px meter padding.
        public const int ReloadHeight = 134;

        private readonly Label title;
        private readonly Label inside;
        private readonly Label artilleryLimits;
        private readonly Label fish;
        private readonly VisualElement infoContents;
        private readonly VisualElement protection;
        private readonly VisualElement reloadMeter;
        private readonly VisualElement reloadFill;
        private readonly VisualElement commands;
        private readonly C3UnitStat[] primaryStats = new C3UnitStat[4];
        private readonly C3UnitStat[] protectionStats = new C3UnitStat[6];
        private readonly List<C3UnitStat> marketResources;
        private bool showMarket;
        private int columns = -1;
        private int reloadPixels = -1;
        private float reload;

        public C3UnitControl()
        {
            AddToClassList("c3-unit-control");
            pickingMode = PickingMode.Ignore;
            (Resources.Load<VisualTreeAsset>("C3UnitControl")
                ?? throw new InvalidOperationException("C3UnitControl.uxml is missing.")).CloneTree(this);
            title = this.Q<Label>("title");
            inside = this.Q<Label>("inside");
            artilleryLimits = this.Q<Label>("artillery-limits");
            fish = this.Q<Label>("fish");
            infoContents = this.Q("info-contents");
            protection = this.Q("protection-stats");
            Portrait = this.Q<C3UnitPortrait>("portrait");
            reloadMeter = this.Q("reload");
            reloadFill = this.Q("reload-fill");
            commands = this.Q("commands");
            for (int index = 0; index < primaryStats.Length; index++)
                primaryStats[index] = this.Q<C3UnitStat>("primary-" + index);
            for (int index = 0; index < protectionStats.Length; index++)
                protectionStats[index] = this.Q<C3UnitStat>("protection-" + index);
            marketResources = this.Q("market-resources").Query<C3UnitStat>().ToList();
            // The coin fills two thirds of its art, so the cell is larger than
            // the row and overhangs it, centred on the digits rather than the
            // line; its padding is the gap to the amount.
            foreach (C3UnitStat stat in marketResources)
            {
                IStyle icon = stat.Q("icon").style;
                icon.width = icon.height = 34;
                icon.marginTop = -5;
                icon.marginBottom = -8;
            }
            C3UI.Localization.C3UiText.ApplyKey(this.Q<Label>("market-sell"), "ui.market.sell", "Sell");
            C3UI.Localization.C3UiText.ApplyKey(this.Q<Label>("market-buy"), "ui.market.buy", "Buy");
            Columns = 0;
            Inside = string.Empty;
            ArtilleryLimits = string.Empty;
            Fish = string.Empty;
            ShowReload = false;
            Reload = 1;
        }

        public override VisualElement contentContainer => commands ?? this;
        public VisualElement Commands => commands;
        public C3UnitPortrait Portrait { get; }
        public bool ShowMarket
        {
            set
            {
                this.Q("market-headers").style.display = value ? DisplayStyle.Flex : DisplayStyle.None;
                this.Q("market-resources").style.display = value ? DisplayStyle.Flex : DisplayStyle.None;
                this.Q("primary-stats").style.display = value ? DisplayStyle.None : DisplayStyle.Flex;
                showMarket = value;
                PlaceProtection();
            }
        }
        // The market's stocks in the resource bar's order: wood, food, stone,
        // gold, iron, coal.
        public void SetMarketResources(IReadOnlyList<string> resources)
        {
            for (int row = 0; row < marketResources.Count; row++) marketResources[row].Text = resources[row];
        }

        // Column-major, as the original flows them: weapon 0 above the shield, weapon 1 beside it.
        public IReadOnlyList<C3UnitStat> PrimaryStats => primaryStats;
        // Row-major: sword, pike, bullet over arrow, cannonball, canister.
        public IReadOnlyList<C3UnitStat> ProtectionStats => protectionStats;

        [UxmlAttribute]
        public string Title
        {
            get => title.text;
            set => title.text = value;
        }

        /// <summary>The command cell columns; the panel is as wide as they are.</summary>
        [UxmlAttribute]
        public int Columns
        {
            get => columns;
            set
            {
                value = Mathf.Max(0, value);
                if (columns == value) return;
                columns = value;
                commands.style.width = value * CellSize;
                style.width = Width(value);
            }
        }

        /// <summary>The info contents; hiding them preserves the full section and its artwork.</summary>
        [UxmlAttribute]
        public bool ShowInfo
        {
            get => infoContents.style.display != DisplayStyle.None;
            set
            {
                infoContents.style.display = value ? DisplayStyle.Flex : DisplayStyle.None;
                title.style.visibility = value ? Visibility.Visible : Visibility.Hidden;
                reloadMeter.style.visibility = value ? Visibility.Visible : Visibility.Hidden;
            }
        }

        /// <summary>
        /// A mine's or ferry's occupancy, in place of the protection row, as
        /// in the original; empty hides it.
        /// </summary>
        [UxmlAttribute]
        public string Inside
        {
            get => inside.text;
            set
            {
                inside.text = value;
                inside.style.display = string.IsNullOrEmpty(value) ? DisplayStyle.None : DisplayStyle.Flex;
                PlaceProtection();
            }
        }

        /// <summary>
        /// An artillery depot's piece counts beside the portrait, as in the
        /// original; empty hides it.
        /// </summary>
        [UxmlAttribute]
        public string ArtilleryLimits
        {
            get => artilleryLimits.text;
            set
            {
                artilleryLimits.text = value;
                artilleryLimits.style.display = string.IsNullOrEmpty(value) ? DisplayStyle.None : DisplayStyle.Flex;
            }
        }

        /// <summary>
        /// Selected fishing boats' catch, in place of the protection row as a
        /// ferry's occupancy is, where the line has the column's full width;
        /// empty hides it.
        /// </summary>
        [UxmlAttribute]
        public string Fish
        {
            get => fish.text;
            set
            {
                fish.text = value;
                fish.style.display = string.IsNullOrEmpty(value) ? DisplayStyle.None : DisplayStyle.Flex;
                PlaceProtection();
            }
        }

        // Display, not visibility: the stat cells set their own visibility.
        private void PlaceProtection() =>
            protection.style.display = !showMarket && string.IsNullOrEmpty(inside.text) && string.IsNullOrEmpty(fish.text)
                ? DisplayStyle.Flex
                : DisplayStyle.None;

        [UxmlAttribute]
        public bool ShowReload
        {
            get => reloadFill.style.display != DisplayStyle.None;
            set => reloadFill.style.display = value ? DisplayStyle.Flex : DisplayStyle.None;
        }

        /// <summary>
        /// The reloaded fraction, 1 when ready. The original rounds it to whole pixels
        /// of the 134px meter and never draws less than one.
        /// </summary>
        [UxmlAttribute]
        public float Reload
        {
            get => reload;
            set
            {
                reload = Mathf.Clamp01(value);
                int pixels = ReloadPixels(reload);
                if (pixels == reloadPixels) return;
                reloadPixels = pixels;
                reloadFill.style.height = pixels;
            }
        }

        public static int ReloadPixels(float fraction) =>
            Mathf.Clamp((int)Mathf.Floor(Mathf.Clamp01(fraction) * ReloadHeight + 0.5f), 1, ReloadHeight);

        public static float Width(int columns) => InfoWidth + Mathf.Max(0, columns) * CellSize + FrameWidth;
    }
}
