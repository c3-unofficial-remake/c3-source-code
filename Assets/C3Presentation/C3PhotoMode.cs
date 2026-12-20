// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using C3Terrain;
using C3UI.Screens.Menu;
using C3UI.Screens.UnitControl;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;

namespace C3Presentation
{
    // Photo mode: a HUD tool window of the camera's settings.
    // While it is open WASD moves the camera, Q and E lower and raise it,
    // Left and Right turn its heading and Up and Down its pitch, Ctrl+PgUp and Ctrl+PgDn change the focal length and Home resets it, as
    // the original's keys do, Enter saves a shot to the screenshots
    // folder and Ctrl+C copies the camera as a client script's line; the
    // game and the chat get none of the keyboard. Closing it
    // puts the camera back as it was.
    internal sealed class C3PhotoMode : IDisposable
    {
        // The focal length's slider spans this factor either side of the map's.
        private const float FocalRange = 4f;
        // Ctrl+PgUp and Ctrl+PgDn change the focal length by this factor a second.
        private const float FocalRate = 2f;

        private readonly UnitControlView hud;
        private readonly Camera camera;
        private readonly C3TerrainCameraController controller;
        private readonly CancellationToken lifetime;
        private readonly C3CheatsDialog dialog;
        private readonly float defaultFocal;
        private Vector2Int framedView;
        private float framedAspect = -1f;
        private readonly (bool Unrestricted, bool FocalEnabled, float Focal, float Depth, Vector3 Position, Quaternion Rotation) restore;
        private (Vector3 Position, Quaternion Rotation, float Focal) shown;
        private Task? shooting;
        private string? lastShot;
        private bool disposed;
        private readonly string folder;
        private readonly Func<bool> freeCameraAllowed;

        // paused and setPaused: the match's pause, as the Pause key reads and
        // switches it; pauseAvailable: whether this player may switch it;
        // world: the client world whose rings and building health bars
        // Markers hides, if any; folder: where shots go (C3UserData.Screenshots).
        public C3PhotoMode(UnitControlView hud, Camera camera, C3TerrainCameraController controller, CancellationToken lifetime,
            Func<bool> paused, Action<bool> setPaused, Func<bool> pauseAvailable, Unity.Entities.World? world, string folder, Func<bool> freeCameraAllowed)
        {
            this.folder = folder;
            this.freeCameraAllowed = freeCameraAllowed;
            this.paused = paused;
            this.pauseAvailable = pauseAvailable;
            this.world = world;
            this.hud = hud;
            this.camera = camera;
            this.controller = controller;
            this.lifetime = lifetime;
            restore = (controller.Unrestricted, controller.FocalProjectionEnabled, controller.ProjectionFocalLength,
                controller.ProjectionDepthOfView, camera.transform.position, camera.transform.rotation);
            defaultFocal = controller.DefaultFocalLength > 0f ? controller.DefaultFocalLength : controller.ProjectionFocalLength;
            Rect bounds = controller.FocusBounds ?? new Rect(-1000f, -1000f, 2000f, 2000f);
            Page = new C3PhotoModePage(bounds, C3TerrainCameraController.FreeMaximumHeight,
                defaultFocal / FocalRange, defaultFocal * FocalRange);
            dialog = new C3CheatsDialog("photo-mode-dialog", "ui.photo.title", "Photo mode", Page, 420);
            dialog.Closed += () => Closed?.Invoke();
            Page.Changed += FollowPage;
            Page.Shoot.clicked += Shoot;
            Page.OpenFolder.clicked += () => C3FileBrowser.Open(folder, lastShot);
            Page.Paused.RegisterValueChangedCallback(evt => setPaused(evt.newValue));
            Page.Paused.SetEnabled(pauseAvailable());
            Page.Markers.RegisterValueChangedCallback(evt => ShowMarkers(evt.newValue));
            controller.Unrestricted = true;
            hud.PhotoMode = true;
            hud.ShowWindow(dialog);
            ShowFrame();
            ShowCamera();
        }

        private readonly Func<bool> paused;
        private readonly Func<bool> pauseAvailable;
        private readonly Unity.Entities.World? world;

        private void ShowMarkers(bool shown)
        {
            hud.MarkersHidden = !shown;
            if (world is not { IsCreated: true }) return;
            if (world.GetExistingSystemManaged<C3Objects.C3SelectionSystem>() is { } rings) rings.MarkersHidden = !shown;
        }

        public UnitControlView Hud => hud;
        public C3PhotoModePage Page { get; }
        // The window's close button or Escape.
        public event Action? Closed;
        // The shot under way, if any.
        internal Task? Shooting => shooting;
        internal string? LastShot => lastShot;

        public void Update()
        {
            if (disposed || controller == null || camera == null) return;
            if (Keyboard.current is { } keyboard && !hud.IsTypingBlocked)
            {
                float deltaTime = Time.unscaledDeltaTime;
                Vector2 movement = new(Axis(keyboard.dKey, keyboard.aKey), Axis(keyboard.wKey, keyboard.sKey));
                controller.Fly(movement.normalized, Axis(keyboard.eKey, keyboard.qKey), deltaTime);
                // Up looks up: a lower pitch.
                controller.Turn(Axis(keyboard.rightArrowKey, keyboard.leftArrowKey),
                    Axis(keyboard.downArrowKey, keyboard.upArrowKey), deltaTime);
                float focal = controller.ProjectionFocalLength;
                if (keyboard.ctrlKey.isPressed)
                    focal *= Mathf.Pow(FocalRate, Axis(keyboard.pageDownKey, keyboard.pageUpKey) * deltaTime);
                if (keyboard.homeKey.wasPressedThisFrame) focal = defaultFocal;
                SetFocal(focal);
                if (keyboard.enterKey.wasPressedThisFrame || keyboard.numpadEnterKey.wasPressedThisFrame) Shoot();
                if (keyboard.ctrlKey.isPressed && keyboard.cKey.wasPressedThisFrame) GUIUtility.systemCopyBuffer = CameraLine();
            }
            if (Page.Paused.value != paused()) C3UI.Screens.Menu.C3EnvironmentPage.ShowToggle(Page.Paused, paused());
            Page.Paused.SetEnabled(pauseAvailable());
            ShowFrame();
            ShowCamera();
        }

        // The camera as a client script sets it.
        internal string CameraLine() => CameraLine(controller);

        // The camera as a scenario sets it: one camera.set line.
        internal static string CameraLine(C3TerrainCameraController controller)
        {
            Transform view = controller.transform;
            Vector3 angles = view.eulerAngles;
            return string.Format(CultureInfo.InvariantCulture,
                "camera.set{{ x = {0:0.##}, z = {1:0.##}, height = {2:0.##}, heading = {3:0.##}, pitch = {4:0.##}, focal = {5:0.##} }}",
                view.position.x, view.position.z, view.position.y, Mathf.Repeat(angles.y, 360f),
                angles.x > 180f ? angles.x - 360f : angles.x, controller.ProjectionFocalLength);
        }

        private static float Axis(UnityEngine.InputSystem.Controls.KeyControl positive, UnityEngine.InputSystem.Controls.KeyControl negative) =>
            (positive.isPressed ? 1f : 0f) - (negative.isPressed ? 1f : 0f);

        private void SetFocal(float focal)
        {
            focal = Mathf.Clamp(focal, Page.FocalLength.lowValue, Page.FocalLength.highValue);
            if (!Mathf.Approximately(focal, controller.ProjectionFocalLength) || !controller.FocalProjectionEnabled)
                controller.SetFocalProjection(focal, controller.ProjectionDepthOfView);
        }

        private void FollowPage()
        {
            camera.transform.SetPositionAndRotation(new Vector3(Page.X.value, Page.Height.value, Page.Z.value),
                Quaternion.Euler(Page.Pitch.value, Page.Heading.value, 0f));
            SetFocal(Page.FocalLength.value);
        }

        private void ShowCamera()
        {
            Transform view = camera.transform;
            if (shown == (view.position, view.rotation, controller.ProjectionFocalLength)) return;
            shown = (view.position, view.rotation, controller.ProjectionFocalLength);
            Vector3 angles = view.eulerAngles;
            Page.ShowCamera(view.position, angles.y, angles.x > 180f ? angles.x - 360f : angles.x, controller.ProjectionFocalLength);
        }

        // The width over height Aspect names, or 0 for the screen's.
        private float Aspect
        {
            get
            {
                string[] parts = Page.Aspect.value.Split(':');
                return parts.Length == 2 &&
                    float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float width) &&
                    float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float height) && height > 0f
                    ? width / height
                    : 0f;
            }
        }

        // The middle of the view at the aspect ratio, as wide or as tall as the view.
        internal static RectInt Crop(Vector2Int view, float aspect)
        {
            if (aspect <= 0f) return new RectInt(0, 0, view.x, view.y);
            int width = view.x, height = view.y;
            if ((float)width / height > aspect) width = Mathf.Max(1, Mathf.RoundToInt(height * aspect));
            else height = Mathf.Max(1, Mathf.RoundToInt(width / aspect));
            return new RectInt((view.x - width) / 2, (view.y - height) / 2, width, height);
        }

        // The HUD fits the shot's part of the screen, the rest darkened.
        private void ShowFrame()
        {
            Vector2Int view = C3Screenshots.ViewSize(camera);
            float aspect = Aspect;
            if (view == framedView && aspect == framedAspect) return;
            framedView = view;
            framedAspect = aspect;
            RectInt crop = Crop(view, aspect);
            hud.PhotoFrame = new Rect((float)crop.x / view.x, (float)crop.y / view.y,
                (float)crop.width / view.x, (float)crop.height / view.y);
        }

        internal void Shoot()
        {
            if (disposed || shooting is { IsCompleted: false }) return;
            shooting = ShootAsync();
        }

        // The shot renders at its own size times the supersampling; the focal
        // length and the interface's scale grow with it, so it keeps the
        // framing and the layout the screen shows. The interface then spans
        // the shot, without this window or the darkened screen around it.
        private async Task ShootAsync()
        {
            Vector2Int view = C3Screenshots.ViewSize(camera);
            RectInt crop = Crop(view, Aspect);
            int scale = Mathf.Clamp(int.Parse(Page.Supersample.value, CultureInfo.InvariantCulture), 1,
                Mathf.Max(1, SystemInfo.maxTextureSize / Mathf.Max(crop.width, crop.height)));
            Vector2Int size = new(crop.width * scale, crop.height * scale);
            string path = Path.Combine(folder, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fffffff") + ".png");
            float focal = controller.ProjectionFocalLength;
            float depth = controller.ProjectionDepthOfView;
            bool withInterface = Page.Interface.value;
            if (withInterface)
            {
                dialog.style.visibility = Visibility.Hidden;
                hud.PhotoFrame = null;
                framedAspect = -1f;
            }
            // The screen gets its view back once the shot has rendered, not
            // after the readback and the save.
            void Release()
            {
                dialog.style.visibility = StyleKeyword.Null;
                if (disposed) return;
                ShowFrame();
                if (controller != null) controller.SetFocalProjection(focal, depth);
            }
            try
            {
                controller.SetFocalProjection(focal * scale, depth);
                await C3Screenshots.Capture(camera, withInterface, path, lifetime, size, scale, Release);
                lastShot = path;
                Debug.Log("Screenshot saved: " + path);
            }
            catch (OperationCanceledException) { }
            catch (Exception exception)
            {
                Debug.LogException(exception);
            }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            hud.PhotoMode = false;
            hud.PhotoFrame = null;
            ShowMarkers(true);
            hud.HideWindow(dialog);
            dialog.RemoveFromHierarchy();
            if (controller == null || camera == null) return;
            controller.RestoreFocalProjection(restore.FocalEnabled, restore.Focal, restore.Depth);
            camera.transform.SetPositionAndRotation(restore.Position, restore.Rotation);
            if (restore.Unrestricted && !freeCameraAllowed()) controller.RestrictToTerrain();
            else controller.Unrestricted = restore.Unrestricted;
        }
    }
}
