// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace C3Net
{
    // Simulated network conditions on what this process sends:
    // GameNetworkingSockets' fake packet settings, which are process-wide, so
    // two processes, or two ends in one, each degrade their own direction once.
    // Set with C3GnsLink.SetFakeConditions or -c3-net-fake "lag=75&loss=1".
    public readonly struct C3NetConditions
    {
        // GameNetworkingSockets' defaults: the jitter shape and the reorder
        // delay only matter with jitter or reorder set.
        public static readonly C3NetConditions None = new(jitterMaxMilliseconds: 100, jitterPercent: 75,
            reorderMilliseconds: 15);

        public C3NetConditions(
            float lossPercent = 0,
            float lagMilliseconds = 0,
            float jitterAverageMilliseconds = 0,
            float jitterMaxMilliseconds = 100,
            float jitterPercent = 75,
            float reorderPercent = 0,
            float reorderMilliseconds = 15,
            float bytesPerSecond = 0)
        {
            LossPercent = lossPercent;
            LagMilliseconds = lagMilliseconds;
            JitterAverageMilliseconds = jitterAverageMilliseconds;
            JitterMaxMilliseconds = jitterMaxMilliseconds;
            JitterPercent = jitterPercent;
            ReorderPercent = reorderPercent;
            ReorderMilliseconds = reorderMilliseconds;
            BytesPerSecond = bytesPerSecond;
        }

        public float LossPercent { get; }
        public float LagMilliseconds { get; }
        // Extra delay per packet, exponential around the average, at most the
        // maximum, for JitterPercent of packets; jitter alone clumps, never
        // reorders.
        public float JitterAverageMilliseconds { get; }
        public float JitterMaxMilliseconds { get; }
        public float JitterPercent { get; }
        // Packets delayed by ReorderMilliseconds more, so later ones overtake.
        public float ReorderPercent { get; }
        public float ReorderMilliseconds { get; }
        // A token bucket over every send of the process; 0 is no limit.
        public float BytesPerSecond { get; }

        public bool IsNone => Values().SequenceEqual(None.Values());

        // The -c3-net-fake keys, each with its GameNetworkingSockets value.
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly (string Key, int Config)[] Keys =
        {
            ("loss", C3GnsNative.ConfigFakePacketLossSend),
            ("lag", C3GnsNative.ConfigFakePacketLagSend),
            ("jitter-avg", C3GnsNative.ConfigFakePacketJitterSendAvg),
            ("jitter-max", C3GnsNative.ConfigFakePacketJitterSendMax),
            ("jitter-pct", C3GnsNative.ConfigFakePacketJitterSendPct),
            ("reorder", C3GnsNative.ConfigFakePacketReorderSend),
            ("reorder-time", C3GnsNative.ConfigFakePacketReorderTime),
            ("rate", C3GnsNative.ConfigFakeRateLimitSendRate)
        };

        private float[] Values() => new[]
        {
            LossPercent, LagMilliseconds, JitterAverageMilliseconds, JitterMaxMilliseconds, JitterPercent,
            ReorderPercent, ReorderMilliseconds, BytesPerSecond
        };

        // The -c3-net-fake table; missing keys keep None's values.
        public static C3NetConditions Parse(IReadOnlyDictionary<string, string> query)
        {
            float[] values = None.Values();
            foreach ((string key, string text) in query)
            {
                int index = Array.FindIndex(Keys, entry => entry.Key == key);
                if (index < 0)
                    throw new FormatException(
                        $"Unknown simulated network key '{key}'; known: {string.Join(", ", Keys.Select(entry => entry.Key))}.");
                if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) || value < 0)
                    throw new FormatException($"Simulated network key '{key}' needs a non-negative number, not '{text}'.");
                values[index] = value;
            }

            return new C3NetConditions(values[0], values[1], values[2], values[3], values[4], values[5], values[6],
                values[7]);
        }

        // The -c3-net-fake value: the keys that differ from None.
        public string ToArgument()
        {
            float[] values = Values();
            float[] defaults = None.Values();
            return string.Join("&", Keys.Select((entry, index) => (entry.Key, Value: values[index], Default: defaults[index]))
                .Where(entry => entry.Value != entry.Default)
                .Select(entry => entry.Key + "=" + entry.Value.ToString(CultureInfo.InvariantCulture)));
        }

        // Every key, so conditions set before are replaced.
        internal void Apply()
        {
            float[] values = Values();
            for (int index = 0; index < Keys.Length; index++)
            {
                if (!C3GnsLink.SetConfig(Keys[index].Config, values[index]))
                    throw new InvalidOperationException(
                        $"GameNetworkingSockets refused the simulated network's {Keys[index].Key}={values[index]}.");
            }
        }

        public override string ToString() => IsNone ? "none" : ToArgument();
    }
}
