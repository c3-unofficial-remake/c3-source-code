// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3UI;
using C3UI.Controls;
using C3UI.Screens.Menu;
using C3UI.Screens.UnitControl;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;

namespace C3Presentation
{
    // The Cameras window in the editor or over a replay:
    // the cameras placed in the world, which recording segments take
    // as their start or end; + Camera keeps the camera as it stands, Go to
    // or a double click moves the view there. The chosen camera carries the
    // editor's move and turn gizmo, and its fields set its position,
    // heading, tilt and focal length. None of it shows in a video.
    internal sealed class C3CamerasMode : IDisposable
    {
        private readonly UnitControlView hud;
        private readonly C3UI.C3HotkeyInput hotkeys;
        private readonly C3PlacedCameras cameras;
        private readonly Action freeCamera;
        private readonly C3CheatsDialog dialog;
        private C3PlacedCameraMarkers? markers;
        private bool markerPressed;
        private int markerReleased = -1;
        private C3PlacedCamera? chosen;
        private bool disposed;
        // A gizmo drag: its handle, the pose and pointer point it began with.
        private C3EditorGizmo.Handle held;
        private C3CameraPose heldPose;
        private Vector3 heldPoint;
        private bool hidden;

        public C3CamerasMode(UnitControlView hud, C3UI.C3HotkeyInput hotkeys, C3RecorderDocument document, Action freeCamera)
        {
            this.hud = hud;
            this.hotkeys = hotkeys;
            this.freeCamera = freeCamera;
            Document = document;
            cameras = document.Cameras;
            Page = new C3CamerasPage();
            dialog = new C3CheatsDialog("cameras-dialog", "ui.cameras.title", "Cameras", Page, C3RecorderMode.WindowWidth);
            dialog.Closed += () => Closed?.Invoke();
            Page.Place.clicked += () => Place();
            Page.GoTo.clicked += GoTo;
            Page.Duplicate.clicked += () => Duplicate();
            Page.SetToView.clicked += SetToView;
            Page.Remove.clicked += () =>
            {
                if (chosen != null) cameras.Remove(chosen);
            };
            // Kept as typed; trimmed once the field is left.
            Page.NameTyped += (camera, name) =>
            {
                if (camera is C3PlacedCamera placed) cameras.Rename(placed, name);
            };
            Page.NameLeft += camera =>
            {
                if (camera is C3PlacedCamera placed && placed.Name != placed.Name.Trim()) cameras.Rename(placed, placed.Name.Trim());
            };
            Page.NumberEntered += (camera, field) =>
            {
                if (camera is C3PlacedCamera placed) ApplySetting(placed, field);
            };
            Page.List.RowClicked += (index, _, _) =>
            {
                chosen = cameras.All[index];
                Show();
            };
            Page.List.RowActivated += index =>
            {
                chosen = cameras.All[index];
                Show();
                GoTo();
            };
            Page.List.RowsDropped += before =>
            {
                if (chosen != null) cameras.Move(chosen, before);
            };
            cameras.Changed += Show;
            hud.WorldPointerTaken = TakesPointer;
            hud.CamerasFlying = true;
            hud.ShowWindow(dialog);
            // The names in the window's language, which it has once shown.
            Page.RegisterCallback<AttachToPanelEvent>(_ => Show());
            Show();
        }

        public UnitControlView Hud => hud;
        internal C3RecorderDocument Document { get; }
        public C3CamerasPage Page { get; }
        public event Action? Closed;
        internal C3PlacedCamera? Chosen => chosen;

        // A camera placed where the viewer's camera stands, and chosen.
        internal C3PlacedCamera Place()
        {
            chosen = cameras.Add(C3CameraPose.Of(Camera.main));
            Show();
            return chosen;
        }

        // A copy of the chosen camera beside it, to the camera's right, and chosen.
        internal C3PlacedCamera? Duplicate()
        {
            if (chosen == null || Camera.main is not { } view) return null;
            C3CameraPose pose = chosen.Pose;
            Vector3 aside = pose.Rotation * Vector3.right * (C3EditorGizmo.Length(view, pose.Position) * DuplicateOffset);
            C3PlacedCamera copy = cameras.Add(C3CameraPose.Standing(pose.Position + aside, pose.Yaw, pose.Pitch, pose.Distance, pose.Focal));
            if (chosen.Name.Length > 0) cameras.Rename(copy, chosen.Name);
            chosen = copy;
            Show();
            return copy;
        }

        // How far a copy stands aside, in gizmo arrow lengths: clear of the original's frame.
        private const float DuplicateOffset = 1.2f;

        // The chosen camera where the view stands, looking where it looks.
        internal void SetToView()
        {
            if (chosen != null && Camera.main is { } view) cameras.Repose(chosen, C3CameraPose.Of(view));
        }

        // The view at the chosen camera, free of any player's.
        internal void GoTo()
        {
            if (chosen == null || Camera.main is not { } camera) return;
            freeCamera();
            chosen.Pose.Apply(camera);
        }

        // One field as typed, for the camera it was typed for; text that
        // reads no number changes nothing.
        private void ApplySetting(C3PlacedCamera camera, C3Input field)
        {
            if (!Contains(camera) || C3CamerasPage.Read(field) is not { } value)
            {
                Show();
                return;
            }
            C3CameraPose pose = camera.Pose;
            Vector3 at = pose.Position;
            float yaw = pose.Yaw, pitch = pose.Pitch, focal = pose.Focal;
            if (field == Page.X) at.x = value;
            else if (field == Page.Y) at.y = value;
            else if (field == Page.Z) at.z = value;
            else if (field == Page.Yaw) yaw = value;
            else if (field == Page.Pitch) pitch = Mathf.Clamp(value, -89f, 89f);
            else if (field == Page.Focal) focal = Mathf.Max(value, 0);
            cameras.Repose(camera, C3CameraPose.Standing(at, yaw, pitch, pose.Distance, focal));
        }

        private void Show()
        {
            if (chosen != null && !Contains(chosen)) chosen = null;
            var names = new List<string>(cameras.All.Count);
            int index = -1;
            for (int each = 0; each < cameras.All.Count; each++)
            {
                C3PlacedCamera camera = cameras.All[each];
                names.Add($"{camera.Number}.  {C3RecorderSegments.CameraName(camera, Text)}");
                if (camera == chosen) index = each;
            }
            (float, float, float, float, float, float)? settings = null;
            if (chosen != null)
            {
                C3CameraPose pose = chosen.Pose;
                Vector3 at = pose.Position;
                settings = (at.x, at.y, at.z, Mathf.Repeat(pose.Yaw, 360f), pose.Pitch, pose.Focal);
            }
            Page.Show(names, index, chosen, chosen?.Name ?? string.Empty, settings);
        }

        private bool Contains(C3PlacedCamera camera)
        {
            foreach (C3PlacedCamera each in cameras.All)
                if (each == camera) return true;
            return false;
        }

        private string Text(string key, string fallback) => C3UI.Localization.C3UiText.KeyOf(Page, key, fallback);

        public void Update(C3PlacedCameraMarkers? visible)
        {
            if (disposed) return;
            markers = visible;
            hidden = visible == null;
            hud.CamerasFlying = !hidden;
            dialog.style.visibility = hidden ? Visibility.Hidden : StyleKeyword.Null;
            if (visible == null)
            {
                if (held != C3EditorGizmo.Handle.None) Document.Flush();
                held = C3EditorGizmo.Handle.None;
                markerPressed = false;
                return;
            }
            if (Camera.main is not { } view) return;
            Fly(view);
            if (Keyboard.current is { } keyboard && !hud.IsTypingBlocked && keyboard[hotkeys.Layout(keyboard).Physical(Key.D)].wasPressedThisFrame &&
                C3Runtime.C3ControlKey.EditChordHeld(keyboard, hotkeys.MacOS))
                Duplicate();
            Drag(view);
            if (chosen == null) return;
            Vector3 at = chosen.Pose.Position;
            C3EditorGizmo.Handle hover = held != C3EditorGizmo.Handle.None || Pointer() is not { } screen || hud.IsPointerOverInterface(screen)
                ? C3EditorGizmo.Handle.None : HandleAt(view, screen);
            visible.Gizmo.Show(view, at, hover, held, 0f,
                held == C3EditorGizmo.Handle.Turn ? Mathf.DeltaAngle(heldPose.Yaw, chosen.Pose.Yaw) : 0f, vertical: true);
        }

        // As photo mode flies it: WASD over the ground, Q and E down and up,
        // the arrows turn it, Shift faster; free of any player's camera. The
        // fly keys are places, not letters: they stay where a US keyboard
        // has them on any layout.
        private void Fly(Camera view)
        {
            // Photo mode flies the view itself.
            if (Keyboard.current is not { } keyboard || hud.IsTypingBlocked || hud.PhotoMode || keyboard.ctrlKey.isPressed ||
                keyboard.leftCommandKey.isPressed || keyboard.rightCommandKey.isPressed ||
                !view.TryGetComponent(out C3Terrain.C3TerrainCameraController controller)) return;
            var movement = new Vector2(Axis(keyboard.dKey, keyboard.aKey), Axis(keyboard.wKey, keyboard.sKey));
            float vertical = Axis(keyboard.eKey, keyboard.qKey);
            float yaw = Axis(keyboard.rightArrowKey, keyboard.leftArrowKey), pitch = Axis(keyboard.downArrowKey, keyboard.upArrowKey);
            if (movement == Vector2.zero && vertical == 0 && yaw == 0 && pitch == 0) return;
            freeCamera();
            controller.Fly(movement.normalized, vertical, Time.unscaledDeltaTime);
            controller.Turn(yaw, pitch, Time.unscaledDeltaTime);
        }

        private static float Axis(UnityEngine.InputSystem.Controls.KeyControl positive, UnityEngine.InputSystem.Controls.KeyControl negative) =>
            (positive.isPressed ? 1f : 0f) - (negative.isPressed ? 1f : 0f);

        private static Vector2? Pointer() => Mouse.current?.position.ReadValue();

        private C3EditorGizmo.Handle HandleAt(Camera view, Vector2 screen) =>
            chosen is { } camera && view.WorldToScreenPoint(camera.Pose.Position).z > view.nearClipPlane
                ? C3EditorGizmo.At(view, camera.Pose.Position, screen, vertical: true) : C3EditorGizmo.Handle.None;

        private bool TakesPointer(Vector2 screen)
        {
            if (hidden || Camera.main is not { } view) return false;
            return held != C3EditorGizmo.Handle.None || markerPressed || markerReleased == Time.frameCount ||
                HandleAt(view, screen) != C3EditorGizmo.Handle.None ||
                Mouse.current?.leftButton.wasPressedThisFrame == true &&
                markers?.Pick(view, cameras.All, chosen, screen) != null;
        }

        // A drag on a handle: an arrow moves the camera along its axis, the
        // square over the ground, the ring turns its heading; at its height.
        private void Drag(Camera view)
        {
            if (Mouse.current is not { } mouse) return;
            if (markerPressed && !mouse.leftButton.isPressed)
            {
                markerPressed = false;
                markerReleased = Time.frameCount;
            }
            Vector2 screen = mouse.position.ReadValue();
            if (mouse.leftButton.wasPressedThisFrame && !hud.IsPointerOverInterface(screen))
            {
                held = HandleAt(view, screen);
                if (held == C3EditorGizmo.Handle.None)
                {
                    if (markers?.Pick(view, cameras.All, chosen, screen) is { } picked)
                    {
                        chosen = picked;
                        markerPressed = true;
                        Show();
                    }
                    return;
                }
                heldPose = chosen!.Pose;
                // The level through the gizmo where the ray meets it ahead,
                // else the plane facing the viewer; kept for the whole drag.
                heldOnLevel = OnLevel(view, screen, heldPose.Position) != null;
                if (held != C3EditorGizmo.Handle.None && Held(view, screen) is { } point) heldPoint = point;
                else held = C3EditorGizmo.Handle.None;
                return;
            }
            if (held == C3EditorGizmo.Handle.None || chosen == null) return;
            if (!mouse.leftButton.isPressed)
            {
                held = C3EditorGizmo.Handle.None;
                Document.Flush();
                return;
            }
            if (Held(view, screen) is not { } now) return;
            Vector3 eye = heldPose.Position;
            C3CameraPose moved;
            if (held == C3EditorGizmo.Handle.Turn)
            {
                float by = Yaw(now - eye) - Yaw(heldPoint - eye);
                moved = C3CameraPose.Standing(eye, heldPose.Yaw + by, heldPose.Pitch, heldPose.Distance, heldPose.Focal);
            }
            else
            {
                // Arrows follow their own axis; the square keeps to the ground.
                Vector3 shift = now - heldPoint;
                if (held != C3EditorGizmo.Handle.Y) shift.y = 0;
                moved = C3CameraPose.Standing(eye + shift, heldPose.Yaw, heldPose.Pitch, heldPose.Distance, heldPose.Focal);
            }
            cameras.Repose(chosen, moved);
        }

        private bool heldOnLevel;

        // The pointer's point for the held handle, so the camera follows it
        // one to one: on an arrow's line the point nearest the pointer's
        // ray; for the square and the ring, on the surface chosen at the press.
        private Vector3? Held(Camera view, Vector2 screen)
        {
            Vector3 eye = heldPose.Position;
            if (held is C3EditorGizmo.Handle.X or C3EditorGizmo.Handle.Z or C3EditorGizmo.Handle.Y)
            {
                Vector3 axis = (Vector3)C3EditorGizmo.Axis(held);
                Ray ray = view.ScreenPointToRay(screen);
                Vector3 from = ray.origin - eye;
                float facing = Vector3.Dot(axis, ray.direction), across = 1f - facing * facing;
                if (across < 1e-5f) return null;
                return eye + axis * ((Vector3.Dot(axis, from) - facing * Vector3.Dot(ray.direction, from)) / across);
            }
            return heldOnLevel ? OnLevel(view, screen, eye) : OnFacing(view, screen, eye);
        }

        // Where the pointer's ray meets the level through the point, ahead of the viewer.
        private static Vector3? OnLevel(Camera view, Vector2 screen, Vector3 point)
        {
            Ray ray = view.ScreenPointToRay(screen);
            return new Plane(Vector3.up, point).Raycast(ray, out float distance) && distance > 0 ? ray.GetPoint(distance) : null;
        }

        // Where the pointer's ray meets the plane through the point facing the
        // viewer: every ray through the view meets it, wherever the viewer stands.
        private static Vector3? OnFacing(Camera view, Vector2 screen, Vector3 point)
        {
            Ray ray = view.ScreenPointToRay(screen);
            return new Plane(-view.transform.forward, point).Raycast(ray, out float distance) ? ray.GetPoint(distance) : null;
        }

        private static float Yaw(Vector3 direction) => Mathf.Atan2(direction.x, direction.z) * Mathf.Rad2Deg;

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            Document.Flush();
            cameras.Changed -= Show;
            if (hud.WorldPointerTaken == TakesPointer) hud.WorldPointerTaken = null;
            hud.CamerasFlying = false;
            hud.HideWindow(dialog);
            dialog.RemoveFromHierarchy();
        }
    }
}
