// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using C3World;

namespace C3Replication
{
    // The camera view a client last reported.
    internal struct C3CameraViewReport : IComponentData
    {
        public float2 Center;
        public float2 HalfExtents;
        public double Time;
        public byte HasCamera;
        public C3PlayerCamera Camera;
    }

    // Reports the ground a client shows and the camera's pose, which the
    // server keeps as the player's saved camera.
    // At most four times a second, and only when the view moved or resized
    // by more than a couple of metres or the pose changed.
    public static class C3ClientCameraView
    {
        private const double Interval = 0.25;
        private const float Change = 2f;

        // The ground the camera shows, as a box.
        // A corner ray over the horizon, or reaching the ground past the far
        // plane, ends at the far plane: nothing farther is drawn. A box larger
        // than a view holds (C3CameraView) is cut to the part nearest the
        // camera, where units are largest on screen; a camera low over the
        // ground would otherwise centre the view far beyond the foreground.
        public static void Footprint(Camera camera, float minimumHeight, float maximumHeight,
            out float2 center, out float2 halfExtents)
        {
            Rect bounds = C3CameraFootprint.Bounds(camera, minimumHeight, maximumHeight);
            float2 minimum = new(bounds.xMin, bounds.yMin);
            float2 maximum = new(bounds.xMax, bounds.yMax);

            Vector3 eye = camera.transform.position;
            float2 span = math.min(maximum - minimum, 2f * C3CameraView.MaximumHalfExtent);
            minimum = math.clamp(new float2(eye.x, eye.z) - span * 0.5f, minimum, maximum - span);
            center = minimum + span * 0.5f;
            halfExtents = span * 0.5f;
        }

        public static void Report(World world, float2 center, float2 halfExtents, C3PlayerCamera? camera = null,
            double? sampleTime = null)
        {
            EntityManager entities = world.EntityManager;
            using EntityQuery reports = entities.CreateEntityQuery(ComponentType.ReadWrite<C3CameraViewReport>());
            double now = sampleTime ?? world.Time.ElapsedTime;
            if (!reports.IsEmpty)
            {
                C3CameraViewReport last = reports.GetSingleton<C3CameraViewReport>();
                if (now - last.Time < Interval ||
                    math.distance(last.Center, center) < Change &&
                    math.all(math.abs(last.HalfExtents - halfExtents) < Change) &&
                    (!camera.HasValue || last.HasCamera != 0 && last.Camera.Near(camera.Value)))
                {
                    return;
                }
            }

            C3CameraView view = new(center, halfExtents);
            C3WireWriter writer = new(16, Allocator.Temp);
            try
            {
                view.Marshal(ref writer);
                if (camera is { } pose) pose.Write(ref writer);
                C3NetworkOutbox.Enqueue(entities, C3NetworkPacketKind.CameraView, C3NetworkTarget.Server, 0, ref writer);
            }
            finally
            {
                writer.Dispose();
            }

            C3CameraViewReport report = new() { Center = center, HalfExtents = view.HalfExtents, Time = now };
            report.HasCamera = camera.HasValue ? (byte)1 : (byte)0;
            report.Camera = camera ?? default;
            if (reports.IsEmpty) entities.CreateEntity(typeof(C3CameraViewReport));
            reports.SetSingleton(report);
        }
    }
}
