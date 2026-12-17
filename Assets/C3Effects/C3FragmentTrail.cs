// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using UnityEngine;

namespace C3Effects
{
    internal sealed class C3FragmentTrail
    {
        private readonly List<C3FragmentTrailPoint> points = new();
        public IReadOnlyList<C3FragmentTrailPoint> Points => points;

        public void Update(Vector3 position, float age, C3TrailDefinition definition)
        {
            int expired = 0;
            while (expired < points.Count && age - points[expired].Age > definition.TimeLimit) expired++;
            if (expired != 0) points.RemoveRange(0, expired);
            if (points.Count != 0 &&
                Vector3.Distance(position, points[^1].Position) < definition.MinDistance) return;
            if (points.Count == definition.VertLimit / 2) points.RemoveAt(0);
            points.Add(new C3FragmentTrailPoint(position, age));
        }
    }

    internal readonly struct C3FragmentTrailPoint
    {
        public C3FragmentTrailPoint(Vector3 position, float age)
        {
            Position = position;
            Age = age;
        }
        public Vector3 Position { get; }
        public float Age { get; }
    }
}
