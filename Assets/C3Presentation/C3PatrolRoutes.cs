// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Objects;
using C3Replication;
using C3Runtime;
using C3Terrain;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

namespace C3Presentation
{
    internal sealed class C3PatrolRoutes : IDisposable
    {
        private readonly C3ClientSession client;
        private readonly C3GroundProjection ground;
        private readonly C3GameCursorSet cursors;
        private readonly EntityQuery selected;
        private readonly Mesh quad;
        private readonly Material path;
        private readonly Material ring;
        private readonly Material cursor;
        private readonly List<Matrix4x4> paths = new();
        private readonly List<Matrix4x4> ends = new();
        private readonly List<Matrix4x4> markers = new();
        private const float EndpointDiameter = 1.3f;
        private const float LineInset = .85f;
        private const float CursorHeight = 1.5f;

        public C3PatrolRoutes(C3ClientSession client, C3GroundProjection ground, C3GameCursorSet cursors)
        {
            this.client = client;
            this.ground = ground;
            this.cursors = cursors;
            selected = client.World.EntityManager.CreateEntityQuery(
                ComponentType.ReadOnly<C3Selected>(), ComponentType.ReadOnly<C3ReplicatedUnitActivityStep>());
            quad = C3TerrainIndicator.Quad("C3 Patrol Route", 64);
            path = C3GeneratedObject.Mark(new Material(Shader.Find("C3/Patrol Route")));
            ring = C3GeneratedObject.Mark(new Material(path));
            cursor = C3GeneratedObject.Mark(new Material(Shader.Find("C3/Formation Preview")));
            cursor.enableInstancing = true;
            cursor.SetFloat("_ZTest", (float)UnityEngine.Rendering.CompareFunction.Always);
            cursor.EnableKeyword("C3_MARKER_OVERLAY");
            cursor.renderQueue = (int)UnityEngine.Rendering.RenderQueue.Transparent + 120;
            ring.SetFloat("_Ring", 1);
            C3TerrainIndicator.Enable(path);
            C3TerrainIndicator.Enable(ring);
        }

        public void Update()
        {
            if (!client.PatrolEnabled) return;
            paths.Clear();
            ends.Clear();
            markers.Clear();
            using var steps = selected.ToComponentDataArray<C3ReplicatedUnitActivityStep>(Allocator.Temp);
            foreach (var step in steps)
                if (step.Patrolling != 0) Route(step.PatrolOrigin, step.PatrolDestination);
            C3TerrainIndicator.DrawInstances(path, quad, paths);
            C3TerrainIndicator.DrawInstances(ring, quad, ends);
            C3TerrainIndicator.DrawInstances(cursor, quad, markers);
        }

        private void Route(float2 a, float2 b)
        {
            // Turning at an endpoint must not reverse the bead pattern.
            if (a.x > b.x || a.x == b.x && a.y > b.y) (a, b) = (b, a);
            float2 delta = b - a;
            float length = math.length(delta);
            if (length > LineInset * 2)
                paths.Add(Matrix4x4.TRS(new Vector3((a.x + b.x) * .5f, 0, (a.y + b.y) * .5f),
                    Quaternion.LookRotation(new Vector3(delta.x, 0, delta.y)),
                    new Vector3(.28f, 1, length - LineInset * 2)));
            End(a);
            End(b);
        }

        private void End(float2 point)
        {
            ends.Add(Matrix4x4.TRS(new Vector3(point.x, 0, point.y), Quaternion.identity,
                new Vector3(EndpointDiameter, 1, EndpointDiameter)));
            Camera camera = Camera.main;
            if (camera == null || cursors.Drawn(C3GameCursorKind.Patrol) is not { } image) return;
            Vector3 position = new(point.x, ground.Height(point.x, point.y) + CursorHeight, point.y);
            Vector3 screen = camera.WorldToScreenPoint(position);
            if (screen.z <= 0) return;
            float pixelsPerMetre = Vector2.Distance(screen, camera.WorldToScreenPoint(position + camera.transform.up));
            float size = image.Texture.width / pixelsPerMetre;
            cursor.SetTexture("_BaseMap", image.Texture);
            markers.Add(Matrix4x4.TRS(position, camera.transform.rotation * Quaternion.Euler(-90, 0, 0),
                Vector3.one * size));
        }

        public void Dispose()
        {
            selected.Dispose();
            C3GeneratedObject.Destroy(quad);
            C3GeneratedObject.Destroy(path);
            C3GeneratedObject.Destroy(ring);
            C3GeneratedObject.Destroy(cursor);
        }
    }
}
