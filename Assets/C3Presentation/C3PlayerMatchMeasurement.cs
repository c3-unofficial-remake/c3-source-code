// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using C3Gameplay;
using C3Objects;
using C3Replication;
using C3Runtime;
using C3Terrain;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Transforms;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace C3Presentation
{
    // A saved match continued on a child server, the local player commanding
    // every country, a scripted workload and a scripted camera, frames
    // sampled for a fixed window.
    internal static class C3PlayerMatchMeasurement
    {
        public static async Task RunAsync(
            C3Session session,
            C3PlayerPerformanceOptions options,
            CancellationToken cancellationToken)
        {
            C3Process process = session.Process;
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = -1;
            IReadOnlyList<C3RosterCountry> saved = await Task.Run(() =>
            {
                using C3MatchContainerReader archive = C3MatchContainerReader.Open(options.MatchFile);
                return C3WorldSnapshot.ReadCountries(archive, options.ContinueTick);
            }, cancellationToken);
            List<C3RosterCountry> countries = new();
            foreach (C3RosterCountry country in saved) countries.Add(new C3RosterCountry(country.Slot, null));
            List<string> serverArguments = new() { "-c3-debug" };
            // The match's script runs on the child server, which plays the match by it.
            C3DevFlags dev = process.Config.Dev;
            if (dev.Script.Length != 0)
            {
                serverArguments.Add("-c3-script");
                serverArguments.Add(Path.GetFullPath(dev.Script));
                serverArguments.Add("-c3-script-args");
                serverArguments.Add(string.Join("&", System.Linq.Enumerable.Select(dev.ScriptArgs,
                    pair => Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value))));
            }
            if (options.Speed.Length != 0)
            {
                serverArguments.Add("-c3-speed");
                serverArguments.Add(options.Speed);
            }
            C3ServerProcessLaunch launch = await C3PresentationLaunch.CreateContinuedServerProcessAsync(process,
                options.GameRoot, options.MatchFile,
                new C3ServerProcessOptions(options.ServerExecutable, C3ServerProcessOptions.LoopbackAddress,
                    serverArguments.ToArray()) { ReplayPath = options.MatchFile },
                cancellationToken, countries, options.ContinueTick);
            C3Match match = await session.Match.LaunchAsync(launch, cancellationToken);
            ServerProcessMatch remote = (ServerProcessMatch)match;
            C3ClientSession client = remote.Client;
            EntityManager entities = client.World.EntityManager;
            Camera camera = Camera.main ?? throw new InvalidOperationException("No main camera.");
            C3TerrainCameraController controller = camera.GetComponent<C3TerrainCameraController>();
            controller.IsInputBlocked = static _ => true;
            controller.IsKeyboardBlocked = static () => true;

            // Replicas arrive over the first frames.
            for (int frame = 0; frame < 60; frame++) await Awaitable.NextFrameAsync(cancellationToken);
            using EntityQuery query = entities.CreateEntityQuery(
                ComponentType.ReadOnly<WorldEntityIdentity>(),
                ComponentType.ReadOnly<WorldEntityOwner>(),
                ComponentType.ReadOnly<LocalTransform>(),
                ComponentType.ReadOnly<C3Selectable>());
            C3MatchWorkload workload = new(entities, query, client);
            workload.Survey();
            float3 focus = workload.Start(options.MatchScenario);
            if (options.CameraFocus is { } point) focus = new float3(point.x, 0f, point.y);
            C3MatchCamera script = new(controller, camera, options.CameraScript, focus, workload.Landmarks());

            for (int frame = 0; frame < options.WarmupFrames; frame++)
            {
                script.Apply(0f);
                if (frame % 240 == 0) Debug.Log($"C3 match measurement: warmup frame {frame} {workload.Census()}.");
                await Awaitable.NextFrameAsync(cancellationToken);
            }

            Debug.Log($"C3 match measurement: window start scenario={options.MatchScenario} camera={options.CameraScript} " +
                $"screen={Screen.width}x{Screen.height} gpu={SystemInfo.graphicsDeviceName}.");
            using ProfilerRecorder allocated = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
            using ProfilerRecorder allocations = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocation In Frame Count");
            using ProfilerRecorder mainThread = ProfilerRecorder.StartNew(ProfilerCategory.Internal, "Main Thread", 1);
            bool profiling = C3PlayerPerformanceHost.BeginBinaryProfile(options.ProfilerLogPath);
            List<C3MatchFrame> frames = new();
            FrameTiming[] timing = new FrameTiming[1];
            double started = Time.realtimeSinceStartupAsDouble;
            double nextOrders = 1;
            bool screenshotTaken = options.ScreenshotPath.Length == 0;
            try
            {
                while (true)
                {
                    float elapsed = (float)(Time.realtimeSinceStartupAsDouble - started);
                    if (elapsed >= options.MeasureSeconds) break;
                    script.Apply(elapsed);
                    if (!screenshotTaken && elapsed >= 2f)
                    {
                        screenshotTaken = true;
                        ScreenCapture.CaptureScreenshot(options.ScreenshotPath);
                    }
                    if (elapsed >= nextOrders)
                    {
                        nextOrders += 1;
                        workload.Refresh();
                    }
                    FrameTimingManager.CaptureFrameTimings();
                    // Without the token: its registration allocates every frame.
                    await Awaitable.NextFrameAsync();
                    cancellationToken.ThrowIfCancellationRequested();
                    // A match server script ends the run when it is done.
                    if (options.MatchScenario == "script" && (remote.Ended.IsCompleted || session.Match.Current != match)) break;
                    if (session.Match.Current != match) throw new InvalidOperationException("The match ended during measurement.");
                    bool timed = FrameTimingManager.GetLatestTimings(1, timing) != 0;
                    frames.Add(new C3MatchFrame
                    {
                        Seconds = elapsed,
                        Delta = Time.unscaledDeltaTime * 1000f,
                        MainThread = mainThread.Valid ? mainThread.LastValue * 1e-6f : timed ? (float)timing[0].cpuMainThreadFrameTime : -1f,
                        PresentWait = timed ? (float)timing[0].cpuMainThreadPresentWaitTime : -1f,
                        RenderThread = timed ? (float)timing[0].cpuRenderThreadFrameTime : -1f,
                        Gpu = timed ? (float)timing[0].gpuFrameTime : -1f,
                        AllocatedBytes = allocated.Valid ? allocated.LastValue : -1,
                        Allocations = allocations.Valid ? allocations.LastValue : -1
                    });
                }
            }
            finally
            {
                C3PlayerPerformanceHost.EndBinaryProfile(profiling);
            }

            // A match its script ended has no world left to count.
            string census = session.Match.Current == match && !remote.Ended.IsCompleted ? workload.Census() : "ended by its script";
            Debug.Log($"C3 match measurement: window end frames={frames.Count} {census}.");
            Write(options, frames, census);
            remote.StopServer();
        }

        private static void Write(C3PlayerPerformanceOptions options, List<C3MatchFrame> frames, string census)
        {
            StringBuilder text = new();
            text.Append("# scenario=").Append(options.MatchScenario).Append(" camera=").Append(options.CameraScript)
                .Append(" screen=").Append(Screen.width).Append('x').Append(Screen.height)
                .Append(" gpu=").Append(SystemInfo.graphicsDeviceName).Append(' ').Append(census).Append('\n');
            text.Append("seconds\tdelta\tmain\tpresent_wait\trender\tgpu\talloc_bytes\tallocs\n");
            foreach (C3MatchFrame frame in frames)
            {
                text.Append(FormattableString.Invariant(
                    $"{frame.Seconds:F3}\t{frame.Delta:F3}\t{frame.MainThread:F3}\t{frame.PresentWait:F3}\t{frame.RenderThread:F3}\t{frame.Gpu:F3}\t{frame.AllocatedBytes}\t{frame.Allocations}\n"));
            }
            string? directory = Path.GetDirectoryName(options.OutputPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            File.WriteAllText(options.OutputPath, text.ToString());
        }

        private struct C3MatchFrame
        {
            public float Seconds;
            public float Delta;
            public float MainThread;
            public float PresentWait;
            public float RenderThread;
            public float Gpu;
            public long AllocatedBytes;
            public long Allocations;
        }
    }

    // The scenario's orders, issued through the client as a player would.
    internal sealed class C3MatchWorkload
    {
        private readonly EntityManager entities;
        private readonly EntityQuery query;
        private readonly C3ClientSession client;
        private string scenario = string.Empty;
        private readonly Dictionary<Entity, Entity> gunTargets = new();

        public C3MatchWorkload(EntityManager entities, EntityQuery query, C3ClientSession client)
        {
            this.entities = entities;
            this.query = query;
            this.client = client;
        }

        private readonly struct Item
        {
            public Item(Entity entity, WorldEntityId id, uint slot, float3 position, string type, C3SelectionGroup group)
            {
                Entity = entity;
                Id = id;
                Slot = slot;
                Position = position;
                Type = type;
                Group = group;
            }

            public Entity Entity { get; }
            public WorldEntityId Id { get; }
            public uint Slot { get; }
            public float3 Position { get; }
            public string Type { get; }
            public C3SelectionGroup Group { get; }
            public bool IsGun => Type is "cannon" or "howitzer" or "framegun" or "mortar" or "multicannon" ||
                Type.StartsWith("cannon", StringComparison.Ordinal) || Type.StartsWith("mortar", StringComparison.Ordinal) ||
                Type.StartsWith("howitzer", StringComparison.Ordinal);
            public bool IsPeasant => Type.StartsWith("pea", StringComparison.Ordinal);
            public bool IsSoldier => Group == C3SelectionGroup.LandUnit && !IsPeasant && !IsGun;
        }

        private List<Item> Items()
        {
            List<Item> items = new();
            using NativeArray<Entity> all = query.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in all)
            {
                if (entities.HasComponent<C3LifeState>(entity) && !entities.GetComponentData<C3LifeState>(entity).IsAlive)
                    continue;
                uint slot = entities.GetComponentData<WorldEntityOwner>(entity).SlotId.Value;
                if (slot == 0) continue;
                C3Selectable selectable = entities.GetComponentData<C3Selectable>(entity);
                items.Add(new Item(entity, entities.GetComponentData<WorldEntityIdentity>(entity).Id, slot,
                    entities.GetComponentData<LocalTransform>(entity).Position, selectable.TypeId.ToString(),
                    selectable.Group));
            }
            return items;
        }

        public void Survey()
        {
            SortedDictionary<string, int> types = new(StringComparer.Ordinal);
            foreach (Item item in Items())
            {
                string key = $"{item.Slot}/{item.Group}/{item.Type}";
                types[key] = types.TryGetValue(key, out int count) ? count + 1 : 1;
            }
            StringBuilder text = new("C3 match survey:");
            foreach (KeyValuePair<string, int> type in types) text.Append(' ').Append(type.Key).Append('=').Append(type.Value);
            Debug.Log(text.ToString());
            foreach (uint slot in Slots())
            {
                Debug.Log(FormattableString.Invariant(
                    $"C3 match survey: slot {slot} soldiers={Count(slot, i => i.IsSoldier)} at {Center(slot, i => i.IsSoldier)} guns={Count(slot, i => i.IsGun)} peasants={Count(slot, i => i.IsPeasant)} buildings={Count(slot, i => i.Group == C3SelectionGroup.Building)} at {Center(slot, i => i.Group == C3SelectionGroup.Building)}"));
            }
        }

        public string Census()
        {
            int units = 0, buildings = 0;
            foreach (Item item in Items())
            {
                if (item.Group == C3SelectionGroup.Building) buildings++;
                else units++;
            }
            return $"units={units} buildings={buildings}";
        }

        private List<uint> Slots()
        {
            SortedSet<uint> slots = new();
            foreach (Item item in Items()) slots.Add(item.Slot);
            return new List<uint>(slots);
        }

        private int Count(uint slot, Func<Item, bool> filter)
        {
            int count = 0;
            foreach (Item item in Items()) if (item.Slot == slot && filter(item)) count++;
            return count;
        }

        private float3 Center(uint slot, Func<Item, bool> filter)
        {
            float3 sum = float3.zero;
            int count = 0;
            foreach (Item item in Items())
            {
                if (item.Slot != slot || !filter(item)) continue;
                sum += item.Position;
                count++;
            }
            return count == 0 ? float3.zero : sum / count;
        }

        // The points the jump camera visits: every country's army and base.
        public List<float3> Landmarks()
        {
            List<float3> points = new();
            foreach (uint slot in Slots())
            {
                points.Add(Center(slot, i => i.Group == C3SelectionGroup.Building));
                points.Add(Center(slot, i => i.IsSoldier));
                points.Add(Center(slot, i => i.IsPeasant));
            }
            return points;
        }

        // Issues the scenario's first orders; returns the point it plays around.
        public float3 Start(string name)
        {
            scenario = name;
            List<uint> slots = Slots();
            if (slots.Count < 2 && name != "economy") throw new InvalidOperationException("The measurement needs two countries.");
            uint first = slots[0], second = slots.Count > 1 ? slots[1] : slots[0];
            switch (name)
            {
                case "fight":
                {
                    float3 a = Center(first, i => i.IsSoldier);
                    float3 b = Center(second, i => i.IsSoldier);
                    float3 middle = (a + b) * 0.5f;
                    AttackMove(first, i => i.IsSoldier || i.IsGun, middle.xz, b.xz - a.xz);
                    AttackMove(second, i => i.IsSoldier || i.IsGun, middle.xz, a.xz - b.xz);
                    return middle;
                }
                case "siege":
                {
                    float3 target = Center(second, i => i.Group == C3SelectionGroup.Building);
                    float3 from = Center(first, i => i.IsGun);
                    AttackMove(first, i => i.IsSoldier, target.xz, target.xz - from.xz);
                    Refresh();
                    return target;
                }
                case "economy":
                    return Center(first, i => i.IsPeasant);
                case "script":
                    return (Center(first, i => i.IsSoldier) + Center(second, i => i.IsSoldier)) * 0.5f;
                default:
                    throw new InvalidOperationException($"Unknown match scenario '{name}'.");
            }
        }

        // Once a second: guns without a living target pick the nearest enemy building.
        public void Refresh()
        {
            if (scenario != "siege") return;
            List<Item> items = Items();
            List<Item> targets = items.FindAll(i => i.Slot != 1 && i.Group == C3SelectionGroup.Building);
            foreach (Item gun in items)
            {
                if (gun.Slot != 1 || !gun.IsGun) continue;
                if (gunTargets.TryGetValue(gun.Entity, out Entity current) && Alive(current)) continue;
                Item? best = null;
                float distance = float.MaxValue;
                foreach (Item target in targets)
                {
                    float d = math.distancesq(gun.Position, target.Position);
                    if (d < distance)
                    {
                        distance = d;
                        best = target;
                    }
                }
                if (best is not { } chosen) continue;
                client.Commands.AttackEntities(new[] { gun.Id }, chosen.Id);
                gunTargets[gun.Entity] = chosen.Entity;
            }
        }

        private bool Alive(Entity entity) => entities.Exists(entity) &&
            (!entities.HasComponent<C3LifeState>(entity) || entities.GetComponentData<C3LifeState>(entity).IsAlive);

        private void AttackMove(uint slot, Func<Item, bool> filter, float2 destination, float2 direction)
        {
            List<WorldEntityId> ids = new();
            foreach (Item item in Items()) if (item.Slot == slot && filter(item)) ids.Add(item.Id);
            if (ids.Count == 0) return;
            PlayerCommandSubmissionResult result = client.Commands.AttackMoveFormation(ids, destination,
                math.normalizesafe(direction, new float2(1, 0)));
            Debug.Log($"C3 match workload: slot {slot} attack-move {ids.Count} to {destination}: {result}.");
        }
    }

    // The camera paths: still over the action, panning across it, zoomed out
    // over it, and jumping between the countries' armies and bases.
    internal sealed class C3MatchCamera
    {
        private readonly C3TerrainCameraController controller;
        private readonly Camera camera;
        private readonly string script;
        private readonly float3 focus;
        private readonly List<float3> landmarks;
        private readonly float height;
        private int lastJump = -1;

        public C3MatchCamera(C3TerrainCameraController controller, Camera camera, string script, float3 focus,
            List<float3> landmarks)
        {
            this.controller = controller;
            this.camera = camera;
            this.script = script;
            this.focus = focus;
            this.landmarks = landmarks;
            height = camera.transform.position.y;
            if (script is not ("static" or "pan" or "overview" or "jumps"))
                throw new InvalidOperationException($"Unknown camera script '{script}'.");
        }

        public void Apply(float seconds)
        {
            switch (script)
            {
                case "static":
                    Place(focus, height);
                    break;
                case "overview":
                    Place(focus, C3TerrainCameraController.MaximumHeight);
                    break;
                case "pan":
                {
                    // 160 world units either side, there and back every 16 seconds.
                    float phase = Mathf.PingPong(seconds / 8f, 1f) * 2f - 1f;
                    Place(focus + new float3(phase * 160f, 0f, phase * 40f), height);
                    break;
                }
                case "jumps":
                {
                    int jump = (int)(seconds / 1.5f);
                    if (jump == lastJump) return;
                    lastJump = jump;
                    Place(landmarks[jump % landmarks.Count], height);
                    break;
                }
            }
        }

        private void Place(float3 point, float y)
        {
            Vector3 position = camera.transform.position;
            if (!Mathf.Approximately(position.y, y))
            {
                position.y = y;
                camera.transform.position = position;
                controller.SyncTransform();
            }
            controller.CenterOnWorldPoint(point, 4096, 4096);
        }
    }
}
