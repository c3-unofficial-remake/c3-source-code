// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using C3Assets;
using UnityEngine;

namespace C3Rendering
{
    [Serializable]
    internal sealed class C3EnvironmentPalette
    {
        private const int MonthsPerYear = 12;
        private const int HoursPerDay = 24;
        private const int DynamicValueCount = 68;

        [SerializeField] private int selectedTableIndex;
        [SerializeField] private C3EnvironmentAppearance staticAppearance = new();
        [SerializeField] private C3EnvironmentAppearance[] dynamicAppearances =
            Array.Empty<C3EnvironmentAppearance>();

        public int SelectedTableIndex => selectedTableIndex;

        public bool IsDynamic => selectedTableIndex < 0;

        public static C3EnvironmentPalette Load(
            C3Assets.C3AssetSet catalog,
            int storedTableIndex)
        {
            C3EnvironmentColorsRow document = catalog.Of("environment").Colors;
            int decodedTableIndex = storedTableIndex - 1;
            int staticTableCount = document.StaticTables.Count;
            int selectedTableIndex =
                decodedTableIndex >= 0 && decodedTableIndex < staticTableCount
                    ? decodedTableIndex
                    : -1;
            C3EnvironmentPalette palette = new()
            {
                selectedTableIndex = selectedTableIndex
            };
            if (selectedTableIndex >= 0)
            {
                palette.staticAppearance = MapStaticAppearance(
                    document.StaticTables[selectedTableIndex]);
                palette.dynamicAppearances = Array.Empty<C3EnvironmentAppearance>();
                return palette;
            }

            if (document.ColorTables.Count != MonthsPerYear)
            {
                throw new InvalidDataException(
                    $"Invalid Cossacks colors library: expected {MonthsPerYear} " +
                    $"palette files, found {document.ColorTables.Count}");
            }

            palette.dynamicAppearances = new C3EnvironmentAppearance[
                MonthsPerYear * HoursPerDay];
            for (int month = 0; month < MonthsPerYear; month++)
            {
                string path = catalog.File(document.ColorTables[month].Path);
                List<string> lines = new();
                foreach (string line in File.ReadAllLines(path))
                {
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        lines.Add(line);
                    }
                }

                if (lines.Count != HoursPerDay)
                {
                    throw new InvalidDataException(
                        $"Invalid Cossacks palette {path}: expected {HoursPerDay} " +
                        $"hour rows, found {lines.Count}");
                }

                for (int hour = 0; hour < HoursPerDay; hour++)
                {
                    palette.dynamicAppearances[month * HoursPerDay + hour] =
                        ParseDynamicAppearance(lines[hour], path, hour);
                }
            }

            return palette;
        }

        public C3EnvironmentAppearance Resolve(DateTime dateTime)
        {
            if (!IsDynamic)
            {
                return staticAppearance;
            }

            C3EnvironmentAppearance current = DynamicAppearance(
                dateTime.Month,
                dateTime.Hour);
            C3EnvironmentAppearance next = DynamicAppearance(
                dateTime.Month,
                (dateTime.Hour + 1) % HoursPerDay);
            return C3EnvironmentAppearance.Lerp(
                current,
                next,
                dateTime.Minute / 60f);
        }

        private C3EnvironmentAppearance DynamicAppearance(int month, int hour)
        {
            return dynamicAppearances[(month - 1) * HoursPerDay + hour];
        }

        private static C3EnvironmentAppearance MapStaticAppearance(
            C3StaticEnvironmentAppearanceRow document)
        {
            return new C3EnvironmentAppearance
            {
                SkyDomeHorizon = document.SkyDomeHorizon.Color,
                SkyDomeTop = document.SkyDomeTop.Color,
                Ambient = document.Ambient.Color,
                CloudColor = document.CloudColor.Color,
                LightAmbient = document.LightAmbient.Color,
                LightDiffuse = document.LightDiffuse.Color,
                LightSpecular = document.LightSpecular.Color,
                MoonAmbient = document.MoonAmbient.Color,
                MoonDiffuse = document.MoonDiffuse.Color,
                MoonSpecular = document.MoonSpecular.Color,
                ShadowColor = document.ShadowBlendingDiffuse.Color,
                SpaceHeightScale = document.SpaceHeightScale,
            };
        }

        private static C3EnvironmentAppearance ParseDynamicAppearance(
            string line,
            string path,
            int hour)
        {
            string[] values = line.Split(',');
            if (values.Length != DynamicValueCount)
            {
                throw new InvalidDataException(
                    $"Invalid Cossacks palette {path} hour {hour}: expected " +
                    $"{DynamicValueCount} values, found {values.Length}");
            }

            int index = 0;
            C3EnvironmentAppearance appearance = new()
            {
                SkyDomeHorizon = ParseByteColor(values, ref index, path, hour),
                SkyDomeTop = ParseByteColor(values, ref index, path, hour)
            };
            // Original palette rows retain unused atmospheric columns.
            index += 4;
            appearance.Ambient = ParseByteColor(values, ref index, path, hour);
            index += 4;
            appearance.CloudColor = ParseByteColor(values, ref index, path, hour);
            appearance.LightAmbient = ParseByteColor(values, ref index, path, hour);
            appearance.LightDiffuse = ParseByteColor(values, ref index, path, hour);
            appearance.LightSpecular = ParseByteColor(values, ref index, path, hour);
            appearance.MoonAmbient = ParseByteColor(values, ref index, path, hour);
            appearance.MoonDiffuse = ParseByteColor(values, ref index, path, hour);
            appearance.MoonSpecular = ParseByteColor(values, ref index, path, hour);
            appearance.ShadowColor = ParseByteColor(values, ref index, path, hour);
            appearance.SpaceHeightScale = ParseSingle(values[66], path, hour);
            return appearance;
        }

        private static Color ParseByteColor(
            IReadOnlyList<string> values,
            ref int index,
            string path,
            int hour)
        {
            return new Color32(
                ParseByte(values[index++], path, hour),
                ParseByte(values[index++], path, hour),
                ParseByte(values[index++], path, hour),
                ParseByte(values[index++], path, hour));
        }

        private static byte ParseByte(string value, string path, int hour)
        {
            if (!byte.TryParse(
                    value.Trim(),
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out byte parsed))
            {
                throw InvalidValue(path, hour, value);
            }

            return parsed;
        }

        private static float ParseSingle(string value, string path, int hour)
        {
            if (!float.TryParse(
                    value.Trim(),
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out float parsed) ||
                !float.IsFinite(parsed))
            {
                throw InvalidValue(path, hour, value);
            }

            return parsed;
        }

        private static InvalidDataException InvalidValue(
            string path,
            int hour,
            string value)
        {
            string row = hour >= 0 ? $" hour {hour}" : string.Empty;
            return new InvalidDataException(
                $"Invalid Cossacks palette value in {path}{row}: {value}");
        }
    }

    [Serializable]
    internal sealed class C3EnvironmentAppearance
    {
        [field: SerializeField] public Color SkyDomeHorizon { get; internal set; }
        [field: SerializeField] public Color SkyDomeTop { get; internal set; }
        [field: SerializeField] public Color Ambient { get; internal set; }
        [field: SerializeField] public Color CloudColor { get; internal set; }
        [field: SerializeField] public Color LightAmbient { get; internal set; }
        [field: SerializeField] public Color LightDiffuse { get; internal set; }
        [field: SerializeField] public Color LightSpecular { get; internal set; }
        [field: SerializeField] public Color MoonAmbient { get; internal set; }
        [field: SerializeField] public Color MoonDiffuse { get; internal set; }
        [field: SerializeField] public Color MoonSpecular { get; internal set; }
        [field: SerializeField] public Color ShadowColor { get; internal set; }
        [field: SerializeField] public float SpaceHeightScale { get; internal set; }

        public static C3EnvironmentAppearance Lerp(
            C3EnvironmentAppearance from,
            C3EnvironmentAppearance to,
            float factor)
        {
            return new C3EnvironmentAppearance
            {
                SkyDomeHorizon = Color.LerpUnclamped(
                    from.SkyDomeHorizon,
                    to.SkyDomeHorizon,
                    factor),
                SkyDomeTop = Color.LerpUnclamped(from.SkyDomeTop, to.SkyDomeTop, factor),
                Ambient = Color.LerpUnclamped(from.Ambient, to.Ambient, factor),
                CloudColor = Color.LerpUnclamped(
                    from.CloudColor,
                    to.CloudColor,
                    factor),
                LightAmbient = Color.LerpUnclamped(
                    from.LightAmbient,
                    to.LightAmbient,
                    factor),
                LightDiffuse = Color.LerpUnclamped(
                    from.LightDiffuse,
                    to.LightDiffuse,
                    factor),
                LightSpecular = Color.LerpUnclamped(
                    from.LightSpecular,
                    to.LightSpecular,
                    factor),
                MoonAmbient = Color.LerpUnclamped(
                    from.MoonAmbient,
                    to.MoonAmbient,
                    factor),
                MoonDiffuse = Color.LerpUnclamped(
                    from.MoonDiffuse,
                    to.MoonDiffuse,
                    factor),
                MoonSpecular = Color.LerpUnclamped(
                    from.MoonSpecular,
                    to.MoonSpecular,
                    factor),
                ShadowColor = Color.LerpUnclamped(
                    from.ShadowColor,
                    to.ShadowColor,
                    factor),
                SpaceHeightScale = Mathf.LerpUnclamped(
                    from.SpaceHeightScale,
                    to.SpaceHeightScale,
                    factor),
            };
        }
    }
}
