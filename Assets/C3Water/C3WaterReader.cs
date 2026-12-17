// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;

namespace C3Water
{
    public readonly struct C3WaterField
    {
        public C3WaterField(
            string name,
            float height,
            float width,
            float offsetY,
            float offsetX,
            float offsetZ)
        {
            Name = name;
            Height = height;
            Width = width;
            OffsetY = offsetY;
            OffsetX = offsetX;
            OffsetZ = offsetZ;
        }

        public string Name { get; }
        public float Height { get; }
        public float Width { get; }
        public float OffsetY { get; }
        public float OffsetX { get; }
        public float OffsetZ { get; }
    }

    public sealed class C3WaterMap
    {
        public C3WaterMap(
            int currentWaterIndex,
            int waterFieldsVersion,
            IReadOnlyList<C3WaterField> fields)
        {
            CurrentWaterIndex = currentWaterIndex;
            WaterFieldsVersion = waterFieldsVersion;
            Fields = fields;
        }

        public int CurrentWaterIndex { get; }
        public int WaterFieldsVersion { get; }
        public IReadOnlyList<C3WaterField> Fields { get; }
    }

}
