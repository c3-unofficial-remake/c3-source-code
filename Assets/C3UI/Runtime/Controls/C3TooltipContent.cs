// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;

namespace C3UI.Controls
{
    /// <summary>
    /// A name and its orange qualifier: the original's upgrade names switch to the
    /// orange <c>upgradevalue</c> style for their effect,
    /// "Train woodworkers (repair all ships)".
    /// </summary>
    public readonly struct C3TooltipName
    {
        public C3TooltipName(string text, string qualifier = "")
        {
            Text = text;
            Qualifier = qualifier;
        }

        public string Text { get; }
        public string Qualifier { get; }

        public override string ToString() => Text + Qualifier;
    }

    /// <summary>
    /// One header pair, "Wood: 1350" or "Time: 75": a white label and an orange
    /// value that turns red when the player cannot pay it.
    /// </summary>
    public readonly struct C3TooltipCost
    {
        public C3TooltipCost(string label, string value, bool shortfall = false)
        {
            Label = label;
            Value = value;
            Shortfall = shortfall;
        }

        public string Label { get; }
        public string Value { get; }
        public bool Shortfall { get; }
    }

    /// <summary>A red "Requires buildings" heading over the missing names.</summary>
    public sealed class C3TooltipRequirement
    {
        public C3TooltipRequirement(string title, IReadOnlyList<C3TooltipName> items)
        {
            Title = title;
            Items = items;
        }

        public string Title { get; }
        public IReadOnlyList<C3TooltipName> Items { get; }
    }

    /// <summary>
    /// The parts of a tooltip, top to bottom: the header (title with its
    /// hotkey, then the cost and time pairs), the description lines, the requirement
    /// groups and the error. A tooltip with only a title is compact and hugs
    /// its text; any other part makes it detailed and 433px wide.
    /// </summary>
    public sealed class C3TooltipContent
    {
        public C3TooltipContent(
            C3TooltipName title,
            string hotkey = "",
            IReadOnlyList<C3TooltipCost>? costs = null,
            string description = "",
            IReadOnlyList<C3TooltipRequirement>? requirements = null,
            string error = "",
            IReadOnlyList<string>? notes = null)
        {
            Title = title;
            Hotkey = hotkey;
            Costs = costs ?? Array.Empty<C3TooltipCost>();
            Description = description;
            Requirements = requirements ?? Array.Empty<C3TooltipRequirement>();
            Error = error;
            Notes = notes ?? Array.Empty<string>();
        }

        public C3TooltipName Title { get; }
        public string Hotkey { get; }
        public IReadOnlyList<C3TooltipCost> Costs { get; }
        // The original's text lines; the tooltip writes each non-blank one as "— line".
        public string Description { get; }
        public IReadOnlyList<C3TooltipRequirement> Requirements { get; }
        public string Error { get; }
        // Paragraphs after the description, in rich text: escape game text
        // with C3Tooltip.Escape. A tooltip with notes hugs its text.
        public IReadOnlyList<string> Notes { get; }

        public bool Detailed => Costs.Count > 0 || Description.Trim().Length > 0 ||
            Requirements.Count > 0 || Error.Length > 0 || Notes.Count > 0;

        public static C3TooltipContent Text(string title, string hotkey = "") => new(new C3TooltipName(title), hotkey);

        internal bool SameContent(C3TooltipContent other)
        {
            if (Title.Text != other.Title.Text || Title.Qualifier != other.Title.Qualifier ||
                Hotkey != other.Hotkey || Description != other.Description || Error != other.Error ||
                Costs.Count != other.Costs.Count || Requirements.Count != other.Requirements.Count ||
                Notes.Count != other.Notes.Count) return false;
            for (int index = 0; index < Notes.Count; index++)
                if (Notes[index] != other.Notes[index]) return false;
            for (int index = 0; index < Costs.Count; index++)
            {
                C3TooltipCost left = Costs[index], right = other.Costs[index];
                if (left.Label != right.Label || left.Value != right.Value || left.Shortfall != right.Shortfall) return false;
            }
            for (int index = 0; index < Requirements.Count; index++)
            {
                C3TooltipRequirement left = Requirements[index], right = other.Requirements[index];
                if (left.Title != right.Title || left.Items.Count != right.Items.Count) return false;
                for (int item = 0; item < left.Items.Count; item++)
                    if (left.Items[item].Text != right.Items[item].Text ||
                        left.Items[item].Qualifier != right.Items[item].Qualifier) return false;
            }
            return true;
        }
    }
}
