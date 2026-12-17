// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;

namespace C3World
{
    // What a ping of a HUD fact or of a tree, stone or deposit names: its
    // topic, which each reader words in its own language.
    public static class C3PingTopics
    {
        public const string Population = "population";
        public const string IdlePeasants = "idle:peasants";
        public const string IdleMines = "idle:mines";
        private const string ResourcePrefix = "resource:";
        private const string StatPrefix = "stat:";

        // A resource of the panel: values its gatherers and its upkeep in
        // gatherers' worth, label the amount shown.
        public static string Resource(C3ResourceKind kind) => ResourcePrefix + kind.ToString().ToLowerInvariant();

        // A unit's stat by its icon: label the value shown.
        public static string Stat(string icon) => StatPrefix + icon;

        public static string Deposit(string kind) => "deposit:" + kind.ToLowerInvariant();
        public static string Surface(C3ResourceKind kind) => "surface:" + kind.ToString().ToLowerInvariant();

        public static bool TryResource(string topic, out C3ResourceKind kind)
        {
            kind = default;
            return topic.StartsWith(ResourcePrefix, StringComparison.Ordinal) &&
                Enum.TryParse(topic[ResourcePrefix.Length..], ignoreCase: true, out kind) &&
                Enum.IsDefined(typeof(C3ResourceKind), kind);
        }

        public static bool TryStat(string topic, out string icon)
        {
            icon = topic.StartsWith(StatPrefix, StringComparison.Ordinal) ? topic[StatPrefix.Length..] : string.Empty;
            return icon.Length > 0;
        }

        public static bool Known(string topic) =>
            topic is Population or IdlePeasants or IdleMines || TryResource(topic, out _) || TryStat(topic, out _);
    }
}
