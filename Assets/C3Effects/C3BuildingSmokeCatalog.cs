// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using C3Assets;
using C3Gameplay;
using UnityEngine;

namespace C3Effects
{
    internal readonly struct C3SmokePoint
    {
        public C3SmokePoint(Vector3 offset, Vector3 up)
        {
            Offset = offset;
            Up = up;
        }
        public Vector3 Offset { get; }
        public Vector3 Up { get; }

        // turn: the owner's (C3BuildingTurn), which the point turns with.
        public Matrix4x4 SourceLocalToWorld(Vector3 ownerPosition, Quaternion? turn = null)
        {
            Vector3 up = turn is { } by ? by * Up : Up;
            // The script wrapper takes Up first, Direction second. Direction is
            // world +Y; reflecting the original's world Z reverses the cross-product axis.
            Vector3 left = -Vector3.Cross(up, Vector3.up).normalized;
            Vector3 position = ownerPosition + (turn is { } around ? around * Offset : Offset);
            return new Matrix4x4(
                new Vector4(left.x, left.y, left.z, 0),
                new Vector4(up.x, up.y, up.z, 0),
                new Vector4(0, 1, 0, 0),
                new Vector4(position.x, position.y, position.z, 1));
        }
    }

    internal sealed class C3BuildingSmokeCatalog
    {
        private const double DamageLimit = 0.85d;
        public const int CreationProgressInterval = 7;
        private readonly Dictionary<string, C3SmokePoint[]> points = new(StringComparer.OrdinalIgnoreCase);

        public C3BuildingSmokeCatalog(string gameRoot)
        {
            foreach (C3Objects.C3ObjectSmokeRow entry in C3Assets.C3AssetSet.ForGameRoot(gameRoot).Of("objects").Smoke)
            {
                if (entry.Points == null) continue;
                int count = Math.Min(80, entry.Points.Count);
                C3SmokePoint[] converted = new C3SmokePoint[count];
                for (int index = 0; index < count; index++)
                {
                    C3Objects.C3ObjectSmokePointRow point = entry.Points[index];
                    Vector3 offset = new(point.Px, point.Py, -point.Pz);
                    Vector3 up = new(point.Nx, point.Ny, -point.Nz);
                    if (!float.IsFinite(offset.x) || !float.IsFinite(offset.y) ||
                        !float.IsFinite(offset.z) || !float.IsFinite(up.x) ||
                        !float.IsFinite(up.y) || !float.IsFinite(up.z) ||
                        up.sqrMagnitude < 0.0001f)
                    {
                        throw new InvalidDataException($"Invalid smoke point {index} for {entry.Sid}.");
                    }
                    // The original's world-relative XYZ offsets, same units, centered on
                    // the owner. Reflect Z once; no model basis, scaling or rounding.
                    converted[index] = new C3SmokePoint(offset, up.normalized);
                }
                points.Add(entry.Sid, converted);
            }
        }

        public IReadOnlyList<C3SmokePoint> Resolve(string objectSid) =>
            points.TryGetValue(objectSid, out C3SmokePoint[] value) ? value : Array.Empty<C3SmokePoint>();

        // slowDeathHitPoints: the rules' (C3DeathRules.SlowDeathHitPoints).
        public static int TargetPointIndex(int hitPoints, int maxHitPoints,
            bool slowDeath, int pointCount, int slowDeathHitPoints)
        {
            if (hitPoints <= 0 || maxHitPoints <= 0 || pointCount == 0) return -1;
            int floor = C3BuildingSlowDeath.SmokeFloor(slowDeath ? (byte)1 : (byte)0, maxHitPoints, slowDeathHitPoints);
            int range = maxHitPoints - floor;
            if (range <= 0) return -1;
            double intensity = 1d - (hitPoints - floor) / (DamageLimit * range);
            return intensity <= 0 ? -1 : (int)Math.Floor(intensity * pointCount);
        }

        public static bool IsCreationTick(int progressTick) =>
            progressTick % CreationProgressInterval == 0;

        public static float CreationRejectionThreshold(
            int activePointCount,
            int targetPointCount,
            int pointCount) =>
            Mathf.Min((1f - 0.5f * (targetPointCount - activePointCount) /
                pointCount) * 0.8f, 0.8f);

    }
}
