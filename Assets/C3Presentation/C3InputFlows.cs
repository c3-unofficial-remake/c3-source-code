// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using C3Gameplay;
using C3Objects;
using C3Terrain;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.InputSystem;
using C3Replication;

namespace C3Presentation
{
    // Player flows over a loaded battle, performed with C3InputFlowDriver: box
    // drags, clicks, double-clicks, Ctrl-clicks, selecting the whole army and
    // a right-drag move. The player performance host and the editor benchmark
    // share them.
    internal sealed class C3InputFlows
    {
        private const float CameraHeight = 125f;
        private const float DragPeriodSeconds = 2f;
        private readonly EntityManager entities;
        private readonly C3InputFlowDriver input;
        private readonly Camera camera;
        private readonly C3TerrainCameraController cameraController;
        private readonly int mapWidth;
        private readonly int mapHeight;
        private readonly EntityQuery units;
        private readonly EntityQuery selected;

        public C3InputFlows(EntityManager entities, C3InputFlowDriver input, int mapWidth, int mapHeight)
        {
            this.entities = entities;
            this.input = input;
            this.mapWidth = mapWidth;
            this.mapHeight = mapHeight;
            camera = Camera.main ?? throw new InvalidOperationException("No main camera.");
            cameraController = camera.GetComponent<C3TerrainCameraController>();
            units = entities.CreateEntityQuery(
                ComponentType.ReadOnly<C3Unit>(), ComponentType.ReadOnly<C3Selectable>(),
                ComponentType.ReadOnly<C3Owner>(), ComponentType.ReadOnly<LocalTransform>(),
                ComponentType.ReadOnly<C3LifeState>());
            selected = entities.CreateEntityQuery(
                ComponentType.ReadOnly<C3Selectable>(), ComponentType.ReadOnly<C3Selected>());
        }

        public int SelectedCount => selected.CalculateEntityCount();

        // Gestures stay clear of the HUD panels and the camera's edge-pan band.
        public static Rect SafeArea => new(
            Screen.width * 0.1f, Screen.height * 0.3f, Screen.width * 0.8f, Screen.height * 0.6f);

        // Centres the farthest camera on the median unit of one side.
        public void Focus(bool own)
        {
            List<float> xs = new(), zs = new();
            foreach (Entity unit in Units(own))
            {
                float3 position = entities.GetComponentData<LocalTransform>(unit).Position;
                xs.Add(position.x);
                zs.Add(position.z);
            }

            if (xs.Count == 0) throw new InvalidOperationException("The side has no living units.");
            xs.Sort();
            zs.Sort();
            FocusOn(new Vector3(xs[xs.Count / 2], 0f, zs[zs.Count / 2]));
        }

        public void FocusOn(Vector3 point)
        {
            Vector3 position = camera.transform.position;
            position.y = CameraHeight;
            camera.transform.position = position;
            cameraController.CenterOnWorldPoint(point, mapWidth, mapHeight);
        }

        public Action<int> Idle() => _ => { };

        // Presses at the safe area's top-left and sweeps the opposite corner
        // back and forth, so the picked set changes every frame.
        public Action<int> Drag(Key held = Key.None)
        {
            Rect area = SafeArea;
            Vector2 anchor = new(area.xMin, area.yMax);
            float started = Time.unscaledTime;
            return frame =>
            {
                input.Keys(held);
                if (frame == 0)
                {
                    input.Pointer(anchor, left: true);
                    return;
                }

                float phase = (Time.unscaledTime - started) * 2f * math.PI / DragPeriodSeconds;
                float extent = 0.675f + 0.325f * math.sin(phase);
                input.Pointer(new Vector2(area.xMin + area.width * extent, area.yMax - area.height * extent), left: true);
            };
        }

        // Presses on even frames and releases on odd ones, moving to the next
        // point after each click. Repeated clicks on one point are the original's
        // double-clicks (within 0.5 s at the same place on the same unit).
        public Action<int> Clicks(Vector2[] points, Key held = Key.None) => frame =>
        {
            input.Keys(held);
            input.Pointer(points[frame / 2 % points.Length], left: frame % 2 == 0);
        };

        // Shift-drags the safe area over each part of the own army in turn;
        // the frames inside one part are press, sweep and release.
        public Action<int> SelectArmy()
        {
            List<Vector3> centres = ArmyViews();
            Rect area = SafeArea;
            const int framesPerView = 6;
            return frame =>
            {
                int view = frame / framesPerView;
                if (view >= centres.Count)
                {
                    input.Keys();
                    input.Pointer(area.center);
                    return;
                }

                int step = frame % framesPerView;
                if (step == 0) FocusOn(centres[view]);
                input.Keys(Key.LeftShift);
                Vector2 point = step switch
                {
                    0 or 1 => new Vector2(area.xMin, area.yMax),
                    2 => area.center,
                    _ => new Vector2(area.xMax, area.yMin)
                };
                input.Pointer(point, left: step < framesPerView - 1);
            };
        }

        // Right-drags a formation line at the bottom of the safe area and
        // releases; the rest of the window watches the army move.
        public Action<int> Move()
        {
            Rect area = SafeArea;
            return frame =>
            {
                input.Keys();
                Vector2 start = new(area.center.x - area.width * 0.2f, area.yMin + area.height * 0.1f);
                Vector2 end = new(area.center.x + area.width * 0.2f, area.yMin + area.height * 0.1f);
                if (frame < 6) input.Pointer(Vector2.Lerp(start, end, frame / 5f), right: frame < 5);
                else input.Pointer(area.center);
            };
        }

        public void Release()
        {
            input.Keys();
            input.Pointer(SafeArea.center);
        }

        // Screen points on living own units of the type, nearest the safe
        // area's centre first.
        public Vector2[] UnitPoints(string type, int count)
        {
            Rect area = SafeArea;
            List<(float Distance, Vector2 Point)> found = new();
            foreach (Entity unit in Units(own: true))
            {
                if (type.Length != 0 && entities.GetComponentData<C3Selectable>(unit).TypeId.ToString() != type) continue;
                Vector3 screen = camera.WorldToScreenPoint(
                    (Vector3)entities.GetComponentData<LocalTransform>(unit).Position + Vector3.up * 0.8f);
                Vector2 point = new(screen.x, screen.y);
                if (screen.z <= 0f || !area.Contains(point)) continue;
                found.Add((Vector2.Distance(point, area.center), point));
            }

            found.Sort((first, second) => first.Distance.CompareTo(second.Distance));
            if (found.Count == 0) throw new InvalidOperationException($"No own {type} unit is on screen.");
            Vector2[] points = new Vector2[Math.Min(count, found.Count)];
            for (int index = 0; index < points.Length; index++) points[index] = found[index].Point;
            return points;
        }

        private List<Entity> Units(bool own)
        {
            List<Entity> result = new();
            using NativeArray<Entity> all = units.ToEntityArray(Allocator.Temp);
            foreach (Entity unit in all)
            {
                if (!entities.GetComponentData<C3LifeState>(unit).IsAlive) continue;
                if ((entities.GetComponentData<C3Owner>(unit).PlayerIndex == 0) == own) result.Add(unit);
            }

            return result;
        }

        // Camera centres whose views tile the own army's bounds.
        private List<Vector3> ArmyViews()
        {
            float3 minimum = new(float.MaxValue), maximum = new(float.MinValue);
            foreach (Entity unit in Units(own: true))
            {
                float3 position = entities.GetComponentData<LocalTransform>(unit).Position;
                minimum = math.min(minimum, position);
                maximum = math.max(maximum, position);
            }

            FocusOn((minimum + maximum) * 0.5f);
            Rect area = SafeArea;
            Plane ground = new(Vector3.up, Vector3.zero);
            Vector3 Project(Vector2 point)
            {
                Ray ray = camera.ScreenPointToRay(point);
                return ground.Raycast(ray, out float distance) ? ray.GetPoint(distance) : Vector3.zero;
            }

            // The safe area's ground footprint, shrunk slightly so views overlap.
            Vector3 bottomLeft = Project(new Vector2(area.xMin, area.yMin));
            Vector3 topRight = Project(new Vector2(area.xMax, area.yMax));
            float width = math.max(1f, math.abs(topRight.x - bottomLeft.x) * 0.9f);
            float depth = math.max(1f, math.abs(topRight.z - bottomLeft.z) * 0.9f);
            List<Vector3> centres = new();
            for (float z = minimum.z + depth * 0.5f; z < maximum.z + depth * 0.5f; z += depth)
            for (float x = minimum.x + width * 0.5f; x < maximum.x + width * 0.5f; x += width)
                centres.Add(new Vector3(x, 0f, z));
            return centres;
        }
    }

    // Frame and allocation statistics of one flow.
    internal sealed class C3FlowWindow
    {
        public string Name = string.Empty;
        public int Frames;
        public double Seconds;
        public double Mean, P95, P99, Max;
        public double MainThreadMean, MainThreadP95;
        public double GcBytesPerFrame;
        public double GcFramesWithAllocation;
        public int Selected;

        public static string Header =>
            "flow\tframes\tseconds\tframe mean ms\tP95\tP99\tmax\tmain thread mean\tmain P95\t" +
            "GC bytes/frame\tframes with GC alloc %\tselected";

        public override string ToString() => FormattableString.Invariant(
            $"{Name}\t{Frames}\t{Seconds:F1}\t{Mean:F2}\t{P95:F2}\t{P99:F2}\t{Max:F2}\t{MainThreadMean:F2}\t{MainThreadP95:F2}\t{GcBytesPerFrame:F0}\t{GcFramesWithAllocation:F1}\t{Selected}");

        // Runs step once per frame for the window, measuring after a warmup.
        public static async Task<C3FlowWindow> MeasureAsync(
            string name,
            Action<int> step,
            double seconds,
            Func<int> selectedCount,
            string profilerLogPath,
            CancellationToken cancellationToken)
        {
            // Camera moves stream content from the server for a few seconds.
            const double WarmupSeconds = 3;
            int capacity = (int)Math.Min(200000, seconds * 2000 + 1);
            double[] frames = new double[capacity];
            double[] mainThread = new double[capacity];
            long[] allocated = new long[capacity];
            FrameTiming[] timing = new FrameTiming[1];
            using ProfilerRecorder gc = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
            Stopwatch clock = Stopwatch.StartNew();
            int frame = 0, count = 0;
            bool measuring = false, profiling = false;
            double measuredFrom = 0;
            try
            {
                while (true)
                {
                    step(frame++);
                    FrameTimingManager.CaptureFrameTimings();
                    await Awaitable.NextFrameAsync(cancellationToken);
                    double elapsed = clock.Elapsed.TotalSeconds;
                    if (!measuring)
                    {
                        if (elapsed < WarmupSeconds) continue;
                        measuring = true;
                        measuredFrom = elapsed;
                        profiling = C3PlayerPerformanceHost.BeginBinaryProfile(profilerLogPath);
                        continue;
                    }

                    if (count < capacity)
                    {
                        frames[count] = Time.unscaledDeltaTime * 1000d;
                        mainThread[count] = FrameTimingManager.GetLatestTimings(1, timing) != 0
                            ? timing[0].cpuMainThreadFrameTime : 0;
                        allocated[count] = gc.Valid ? gc.LastValue : -1;
                        count++;
                    }

                    if (elapsed - measuredFrom >= seconds) break;
                }
            }
            finally
            {
                C3PlayerPerformanceHost.EndBinaryProfile(profiling);
            }

            double wall = clock.Elapsed.TotalSeconds - measuredFrom;
            C3FlowWindow result = new()
            {
                Name = name,
                Frames = count,
                Seconds = wall,
                Selected = selectedCount()
            };
            long totalAllocated = 0;
            int allocatingFrames = 0;
            for (int index = 0; index < count; index++)
            {
                if (allocated[index] < 0)
                {
                    totalAllocated = -count;
                    break;
                }

                totalAllocated += allocated[index];
                if (allocated[index] > 0) allocatingFrames++;
            }

            result.GcBytesPerFrame = count == 0 ? 0 : totalAllocated / (double)count;
            result.GcFramesWithAllocation = count == 0 ? 0 : allocatingFrames * 100d / count;
            Array.Sort(frames, 0, count);
            result.Mean = Average(frames, count);
            result.P95 = Percentile(frames, count, 0.95);
            result.P99 = Percentile(frames, count, 0.99);
            result.Max = count == 0 ? 0 : frames[count - 1];
            Array.Sort(mainThread, 0, count);
            result.MainThreadMean = Average(mainThread, count);
            result.MainThreadP95 = Percentile(mainThread, count, 0.95);
            return result;
        }

        private static double Average(double[] values, int count)
        {
            double sum = 0;
            for (int index = 0; index < count; index++) sum += values[index];
            return count == 0 ? 0 : sum / count;
        }

        private static double Percentile(double[] sorted, int count, double fraction) =>
            count == 0 ? 0 : sorted[Math.Max(0, (int)Math.Ceiling(count * fraction) - 1)];
    }
}
