// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Text.RegularExpressions;
using UnityEngine;
using UnityEngine.Rendering;

namespace C3Runtime
{
    public enum C3GpuKind { Unknown, Software, Integrated, Discrete }

    // The graphics device as the engine reports it. Unity has no
    // integrated/discrete flag and an integrated GPU reports the shared
    // memory it may borrow as its own, so the kind comes from the vendor
    // and the device name.
    public readonly struct C3Gpu
    {
        public readonly string Name;
        public readonly string Vendor;
        public readonly int VendorId;
        public readonly int MemoryMegabytes;
        public readonly GraphicsDeviceType Api;

        public C3Gpu(string name, string vendor, int vendorId, int memoryMegabytes, GraphicsDeviceType api) =>
            (Name, Vendor, VendorId, MemoryMegabytes, Api) = (name ?? string.Empty, vendor ?? string.Empty, vendorId,
                memoryMegabytes, api);

        // No graphics device to ask about, as on a server.
        public static readonly C3Gpu None = new(string.Empty, string.Empty, 0, 0, GraphicsDeviceType.Null);

        // Main thread only.
        public static C3Gpu Current => new(SystemInfo.graphicsDeviceName, SystemInfo.graphicsDeviceVendor,
            SystemInfo.graphicsDeviceVendorID, SystemInfo.graphicsMemorySize, SystemInfo.graphicsDeviceType);

        private const int Amd = 0x1002, Intel = 0x8086, Nvidia = 0x10DE, Apple = 0x106B, Microsoft = 0x1414,
            Mesa = 0x10005;

        private static readonly Regex SoftwareName = new(@"llvmpipe|lavapipe|softpipe|swiftshader|basic render",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        // Arc A- and B-series cards; Arc without a model number is the
        // integrated Arc of Intel's laptop processors.
        private static readonly Regex IntelDiscreteName = new(@"\bArc\b.*\b[AB]\d{3}",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        // A processor's Radeon: "Radeon(TM) Graphics", "Radeon Vega 8
        // Graphics", "Radeon 680M", a handheld's "Custom GPU", or the
        // driver's codename for an APU.
        private static readonly Regex AmdIntegratedName = new(
            @"Radeon(\(TM\))? (Vega \d+ )?Graphics|\b\d{3}M\b|Custom GPU|RADV (RAVEN|RAVEN2|RENOIR|CEZANNE|BARCELO|REMBRANDT|MENDOCINO|PHOENIX|GFX1103|GFX1150|GFX1151|STRIX|VANGOGH)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex AmdDiscreteName = new(@"\bRX\b|\bPro\b|FirePro",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public C3GpuKind Kind
        {
            get
            {
                if (Api == GraphicsDeviceType.Null) return C3GpuKind.Unknown;
                if (VendorId is Microsoft or Mesa || SoftwareName.IsMatch(Name)) return C3GpuKind.Software;
                if (VendorId == Nvidia || Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
                    return C3GpuKind.Discrete;
                if (VendorId == Intel || Name.StartsWith("Intel", StringComparison.OrdinalIgnoreCase))
                    return IntelDiscreteName.IsMatch(Name) ? C3GpuKind.Discrete : C3GpuKind.Integrated;
                if (VendorId == Amd || Name.Contains("AMD", StringComparison.OrdinalIgnoreCase) ||
                    Name.Contains("Radeon", StringComparison.OrdinalIgnoreCase))
                    return AmdIntegratedName.IsMatch(Name) && !AmdDiscreteName.IsMatch(Name)
                        ? C3GpuKind.Integrated : C3GpuKind.Discrete;
                // Apple silicon shares the system's memory.
                if (VendorId == Apple || Name.StartsWith("Apple", StringComparison.OrdinalIgnoreCase))
                    return C3GpuKind.Integrated;
                return C3GpuKind.Unknown;
            }
        }

        // Intel's processor graphics other than the Arc ones.
        internal bool IsIntelProcessorGraphics => Kind == C3GpuKind.Integrated &&
            (VendorId == Intel || Name.StartsWith("Intel", StringComparison.OrdinalIgnoreCase)) &&
            !Name.Contains("Arc", StringComparison.OrdinalIgnoreCase);
    }
}
