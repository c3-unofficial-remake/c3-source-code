// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using C3UI.Screens.UnitControl;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3Presentation
{
    internal sealed class C3PlacedCameraMarkers : IDisposable
    {
        private const float FrameReach = .8f;
        private const float PickPixels = 8f;
        private static readonly Color FrameColor = new(.9f, .9f, .9f, .9f), ChosenColor = new(.96f, .62f, .2f, 1f);
        private readonly VisualElement labels = new() { name = "camera-markers", pickingMode = PickingMode.Ignore };
        private readonly List<Label> numbers = new();
        private readonly List<(Vector3 From, Vector3 To, Color Color)> rods = new();

        public C3PlacedCameraMarkers(UnitControlView hud)
        {
            Hud = hud;
            Gizmo = new C3EditorGizmo(() => hud.ShowingAsPlayed || hud.PhotoMode);
            labels.style.position = Position.Absolute;
            labels.style.left = labels.style.top = labels.style.right = labels.style.bottom = 0;
            hud.SetWorldMarkers(labels);
        }

        public UnitControlView Hud { get; }
        public C3EditorGizmo Gizmo { get; }

        public void Hide()
        {
            labels.style.display = DisplayStyle.None;
            Gizmo.Hide();
        }

        public void Show(Camera view, IReadOnlyList<C3PlacedCamera> cameras, C3PlacedCamera? chosen)
        {
            labels.style.display = DisplayStyle.Flex;
            while (numbers.Count > cameras.Count)
            {
                numbers[^1].RemoveFromHierarchy();
                numbers.RemoveAt(numbers.Count - 1);
            }
            while (numbers.Count < cameras.Count)
            {
                var number = new Label { pickingMode = PickingMode.Ignore };
                number.AddToClassList("recorder-camera-marker-number");
                number.style.position = Position.Absolute;
                labels.Add(number);
                numbers.Add(number);
            }
            rods.Clear();
            Span<Vector3> corners = stackalloc Vector3[7];
            for (int index = 0; index < cameras.Count; index++)
            {
                C3PlacedCamera camera = cameras[index];
                Vector3 eye = camera.Pose.Position;
                Vector3 seen = view.WorldToScreenPoint(eye);
                Label number = numbers[index];
                bool visible = seen.z > view.nearClipPlane;
                number.style.display = visible ? DisplayStyle.Flex : DisplayStyle.None;
                if (!visible) continue;
                Color color = camera == chosen ? ChosenColor : FrameColor;
                Frame(view, camera.Pose, corners);
                for (int corner = 0; corner < 4; corner++)
                {
                    rods.Add((eye, corners[corner], color));
                    rods.Add((corners[corner], corners[(corner + 1) % 4], color));
                }
                for (int corner = 0; corner < 3; corner++)
                    rods.Add((corners[4 + corner], corners[4 + (corner + 1) % 3], color));
                number.text = camera.Number.ToString(CultureInfo.InvariantCulture);
                if (labels.panel == null) continue;
                Vector2 local = labels.WorldToLocal(PanelPoint(view, seen));
                number.style.left = local.x + 6;
                number.style.top = local.y - 22;
            }
            Gizmo.ShowRods(view, rods);
        }

        public C3PlacedCamera? Pick(Camera view, IReadOnlyList<C3PlacedCamera> cameras, C3PlacedCamera? chosen, Vector2 screen)
        {
            C3PlacedCamera? picked = null;
            float nearest = float.PositiveInfinity;
            Span<Vector3> corners = stackalloc Vector3[7];
            Span<Vector3> side = stackalloc Vector3[3];
            for (int index = 0; index < cameras.Count; index++)
            {
                C3PlacedCamera camera = cameras[index];
                Vector3 eye = camera.Pose.Position;
                float depth = view.WorldToScreenPoint(eye).z;
                if (camera == chosen || depth <= view.nearClipPlane || depth >= nearest) continue;
                Frame(view, camera.Pose, corners);
                bool hit = index < numbers.Count && labels.panel != null && numbers[index].resolvedStyle.display != DisplayStyle.None &&
                    numbers[index].worldBound.Contains(PanelPoint(view, screen));
                hit |= C3EditorGizmo.Inside(view, screen, corners[..4]) || C3EditorGizmo.Inside(view, screen, corners[4..]);
                side[0] = eye;
                for (int corner = 0; corner < 4 && !hit; corner++)
                {
                    side[1] = corners[corner];
                    side[2] = corners[(corner + 1) % 4];
                    hit = C3EditorGizmo.Inside(view, screen, side) ||
                        C3EditorGizmo.Near(view, screen, eye, side[1], PickPixels) ||
                        C3EditorGizmo.Near(view, screen, side[1], side[2], PickPixels);
                }
                if (!hit) continue;
                picked = camera;
                nearest = depth;
            }
            return picked;
        }

        private Vector2 PanelPoint(Camera view, Vector2 screen)
        {
            Rect area = labels.panel.visualTree.layout;
            Rect pixels = view.pixelRect;
            return new Vector2((screen.x - pixels.x) / pixels.width * area.width,
                (1f - (screen.y - pixels.y) / pixels.height) * area.height);
        }

        // The pyramid's base, then the triangle that marks its up direction.
        private static void Frame(Camera view, C3CameraPose pose, Span<Vector3> corners)
        {
            Vector3 eye = pose.Position;
            Quaternion rotation = pose.Rotation;
            float reach = C3EditorGizmo.Length(view, eye) * FrameReach;
            float tangent = Mathf.Tan(view.fieldOfView * .5f * Mathf.Deg2Rad);
            if (pose.Focal > 0 && view.TryGetComponent(out C3Terrain.C3TerrainCameraController controller) &&
                controller.ProjectionFocalLength > 0)
                tangent *= controller.ProjectionFocalLength / pose.Focal;
            float half = reach * tangent, wide = half * view.aspect;
            Vector3 Point(float x, float y, float z) => eye + rotation * new Vector3(x, y, z);
            corners[0] = Point(-wide, -half, reach);
            corners[1] = Point(wide, -half, reach);
            corners[2] = Point(wide, half, reach);
            corners[3] = Point(-wide, half, reach);
            corners[4] = Point(-wide * .5f, half * 1.1f, reach);
            corners[5] = Point(wide * .5f, half * 1.1f, reach);
            corners[6] = Point(0, half * 1.6f, reach);
        }

        public void Dispose()
        {
            Gizmo.Dispose();
            Hud.SetWorldMarkers(null);
        }
    }
}
