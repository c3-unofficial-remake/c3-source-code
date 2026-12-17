// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Objects;
using C3Terrain;
using C3UI.Screens.UnitControl;
using C3World;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.InputSystem;

namespace C3Presentation
{
    // The editor's brushes: the Terrain window's height brush
    // (C3WorldEditingClient.Sculpting) and the Scenery window's scatter, fill
    // and erase (Scattering). The circle follows the pointer over the map,
    // and while the left button is held it sends a step every StepSeconds.
    // A height step's amount is the strength times the time since the last;
    // Flatten keeps the height under the pointer where the stroke began. The
    // server answers with the patch or the objects.
    internal sealed class C3EditorBrushTool
    {
        // Under the server's cap on brush steps (C3WorldEditingServer).
        private const float StepSeconds = 0.08f;

        private readonly C3ClientSession client;
        private readonly C3GroundProjection projection;
        private readonly UnitControlView unitControl;
        private readonly C3MoveOrderFeedback feedback;
        private readonly C3RangeIndicator[] circle = new C3RangeIndicator[1];
        private bool shown;
        private bool painting;
        private float level;
        private float lastStep;

        public C3EditorBrushTool(C3ClientSession client, C3GroundProjection projection, UnitControlView unitControl,
            C3MoveOrderFeedback feedback)
        {
            this.client = client;
            this.projection = projection;
            this.unitControl = unitControl;
            this.feedback = feedback;
        }

        // Takes the frame's input while a brush is on.
        public bool Process(Camera? camera)
        {
            C3WorldEditingClient editing = client.Editing;
            if (editing.Sculpting == null && editing.Scattering == null || !editing.Available)
            {
                painting = false;
                Hide();
                return false;
            }
            unitControl.HasPlacementTool = true;
            // The scenery placement ghost and its mirror images give way.
            if (editing.Scattering != null)
            {
                feedback.HideConstructionPreview();
                feedback.HideWallPreview();
            }
            Mouse? mouse = Mouse.current;
            if (mouse == null || camera == null) return true;
            Vector2 screen = mouse.position.ReadValue();
            if (unitControl.IsWorldInputBlocked(screen) || !projection.TryProject(camera, screen, out Vector3 point))
            {
                Hide();
                return true;
            }
            float radius = editing.BrushRadius;
            circle[0] = new C3RangeIndicator(point, 0f, radius);
            feedback.ShowPlacementRanges(circle);
            shown = true;
            float now = Time.realtimeSinceStartup;
            if (mouse.leftButton.wasPressedThisFrame)
            {
                painting = true;
                level = point.y;
                lastStep = now - StepSeconds;
                editing.BeginStroke();
            }
            if (!mouse.leftButton.isPressed) painting = false;
            if (!painting || now - lastStep < StepSeconds) return true;
            var at = new float2(point.x, point.z);
            switch (editing.Scattering)
            {
                case C3SceneryBrushMode.Scatter:
                    editing.ScatterScenery(at, radius);
                    break;
                case C3SceneryBrushMode.Fill:
                    editing.FillScenery(at, radius);
                    break;
                case C3SceneryBrushMode.Erase:
                    editing.EraseScenery(at, radius);
                    break;
                default:
                    if (editing.Sculpting is { } mode)
                        editing.Brush(mode, at, Math.Min(1f, (now - lastStep) * editing.BrushStrength), level);
                    break;
            }
            lastStep = now;
            return true;
        }

        private void Hide()
        {
            if (!shown) return;
            shown = false;
            feedback.ShowPlacementRanges(Array.Empty<C3RangeIndicator>());
        }
    }
}
