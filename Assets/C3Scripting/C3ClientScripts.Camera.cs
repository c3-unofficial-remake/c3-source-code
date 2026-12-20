// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Linq;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using C3Lua;
using C3Presentation;
using C3Terrain;
using C3UI.Screens.UnitControl;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3Scripting
{
    // The camera as photo mode shows it: where it stands on the map (x, z)
    // and how high, its heading in degrees clockwise from north, its pitch
    // in degrees below the horizon and its focal length; and whether a
    // script holds it.
    [C3LuaRecord]
    internal sealed class C3ScriptCamera
    {
        public double X;
        public double Z;
        public double Height;
        public double Heading;
        public double Pitch;
        public double Focal;
        public bool Held;
        // The view's height in pixels: the focal length frames the same
        // ground at a height in proportion.
        public double Rows;
    }

    // What camera.set changes, as C3ScriptCamera names it; what it leaves
    // out stays as it is.
    [C3LuaRecord(Read = true)]
    internal sealed class C3ScriptCameraPose
    {
        public double? X;
        public double? Z;
        public double? Height;
        public double? Heading;
        public double? Pitch;
        public double? Focal;
        // How far the view reaches, in metres: a camera pulled far back
        // over a big map sees its far side.
        public double? Depth;
    }

    internal sealed partial class C3ClientScripts
    {
        // The camera's projection before a script took it, which release puts back.
        private (bool Enabled, float Focal, float Depth)? cameraHeld;
        private bool hidHud;
        private bool faded;
        private bool hidMarkers;
        private bool hidFog;
        private bool smoked;
        // The smoke screen.smoke set and the combat presentation it set it on,
        // which a replay's rebuild replaces.
        private (float Lifetime, float Scale) smoke = (1f, 1f);
        private C3ReplicaCombatPresentationSystem? smokedOn;
        private readonly System.Collections.Generic.HashSet<string> hiddenParts = new();
        private C3UI.Controls.C3Message? caption;
        private VisualElement? cursor;
        private C3GameCursorSet? cursors;
        // Where input.pointer put the pointer, as fractions of the view from its top left.
        private float2 pointer = new(.5f, .5f);
        // Frame time since the runtime began: unscaled, or the capture clock
        // while one records, as the camera controller steps.
        private double frameTime;
        private TaskCompletionSource<double>? nextFrame;

        // The runtime's slice, once a frame: threads waiting for the frame go on first.
        private void Frame()
        {
            Advance();
            host?.Tick();
        }

        // A frame's time passes: threads waiting for it may go on in the slice after.
        // What a scenario's author previews it at: its frame time runs this
        // many times as fast as the clock's.
        internal float PreviewSpeed { get; set; } = 1f;

        internal void Advance()
        {
            double step = (Time.captureDeltaTime > 0f ? Time.captureDeltaTime : Time.unscaledDeltaTime) * PreviewSpeed;
            frameTime += step;
            TaskCompletionSource<double>? due = nextFrame;
            nextFrame = null;
            due?.SetResult(step);
            ShowCursor();
            KeepSky();
            KeepSmoke();
            // The HUD sets some parts' display itself (the resources bar, by
            // the economy shown) after this: hidden takes them out of the
            // layout and the input, and their visibility keeps them unseen.
            if (hiddenParts.Count > 0 && view.Hud() is { } hud && hud != null && hud.hud != null)
                foreach (string name in hiddenParts)
                    if (name != "orders")
                        foreach (VisualElement part in PartElements(name))
                            if (part.style.display != DisplayStyle.None)
                            {
                                // What the HUD shows it as now, for the part to come back so.
                                if (partStyles.TryGetValue(part, out var kept)) partStyles[part] = (part.style.display, kept.Visibility);
                                part.style.display = DisplayStyle.None;
                            }
        }

        // Frame time in seconds: it runs while the match is paused and never
        // jumps with a seek.
        [C3ScriptFunction("time.now")]
        internal double Now() => frameTime;

        // Waits for the next frame; answers the seconds it took.
        [C3ScriptFunction("time.frame")]
        private Task<double> NextFrame(CancellationToken cancellationToken) => (nextFrame ??= new TaskCompletionSource<double>()).Task;

        [C3ScriptFunction("camera.get")]
        private C3ScriptCamera GetCamera()
        {
            Transform pose = Camera.transform;
            Vector3 angles = pose.eulerAngles;
            return new C3ScriptCamera
            {
                X = pose.position.x, Z = pose.position.z, Height = pose.position.y, Heading = Mathf.Repeat(angles.y, 360f),
                Pitch = angles.x > 180f ? angles.x - 360f : angles.x, Focal = Camera.ProjectionFocalLength, Held = cameraHeld != null,
                Rows = Camera.TryGetComponent(out UnityEngine.Camera screen) ? screen.pixelHeight : Screen.height
            };
        }

        // Takes the camera and sets what the pose gives: the player's keys,
        // mouse and a followed player's camera no longer move it.
        [C3ScriptFunction("camera.set")]
        private void SetCamera(C3ScriptCameraPose pose)
        {
            Staged("camera.set");
            C3TerrainCameraController controller = Camera;
            TakeCamera();
            Transform at = controller.transform;
            Vector3 angles = at.eulerAngles;
            at.SetPositionAndRotation(
                new Vector3((float)(pose.X ?? at.position.x), (float)(pose.Height ?? at.position.y), (float)(pose.Z ?? at.position.z)),
                Quaternion.Euler((float)(pose.Pitch ?? angles.x), (float)(pose.Heading ?? angles.y), 0f));
            if (pose.Focal is <= 0) throw new C3LuaException("camera.set: the focal length is above 0.");
            if (pose.Depth is <= 0) throw new C3LuaException("camera.set: the depth of view is above 0.");
            if (pose.Focal != null || pose.Depth != null)
                controller.SetFocalProjection((float)(pose.Focal ?? controller.ProjectionFocalLength),
                    (float)(pose.Depth ?? controller.ProjectionDepthOfView));
        }

        // Takes the camera where it stands.
        [C3ScriptFunction("camera.take")]
        private void TakeCamera()
        {
            Staged("camera.take");
            C3TerrainCameraController controller = Camera;
            if (cameraHeld != null) return;
            cameraHeld = (controller.FocalProjectionEnabled, controller.ProjectionFocalLength, controller.ProjectionDepthOfView);
            controller.Scripted = true;
        }

        // Gives the camera back to the player where it stands, with the
        // focal length it had when taken.
        [C3ScriptFunction("camera.release")]
        private void ReleaseCamera()
        {
            if (cameraHeld is not { } before) return;
            cameraHeld = null;
            lent = null;
            if (view.Rig() is not { } controller || controller == null) return;
            controller.Scripted = false;
            controller.RestoreFocalProjection(before.Enabled, before.Focal, before.Depth);
            controller.SyncTransform();
        }

        // The editor bar's Pause lends the player a camera the script
        // holds: it moves freely, and goes back where it was on resume.
        private (Vector3 Position, Quaternion Rotation)? lent;

        internal void LendCamera(bool lend)
        {
            if (cameraHeld == null || view.Rig() is not { } controller || controller == null) return;
            Transform at = controller.transform;
            if (lend && lent == null)
            {
                lent = (at.position, at.rotation);
                controller.Scripted = false;
                controller.SyncTransform();
            }
            else if (!lend && lent is { } pose)
            {
                lent = null;
                controller.Scripted = true;
                at.SetPositionAndRotation(pose.Position, pose.Rotation);
            }
        }

        // The camera as camera.set gives it, as the editor bar copies it.
        internal string? CameraLine() => view.Rig() is { } controller && controller != null
            ? C3Presentation.C3PhotoMode.CameraLine(controller)
            : null;

        // Puts the camera at the match's start view, its heading and focal
        // length the map's own, as the reset key does.
        [C3ScriptFunction("camera.reset")]
        private void ResetCamera()
        {
            Staged("camera.reset");
            C3TerrainCameraController controller = Camera;
            controller.ResetDefaultView();
            if (cameraHeld != null) cameraHeld = (controller.FocalProjectionEnabled, controller.ProjectionFocalLength, controller.ProjectionDepthOfView);
        }

        // Where a point of the ground (or height above the map's zero, when
        // given) shows on the screen: a point whose x is the share of the
        // view across from its left and z down from its top; nil behind the
        // camera. input.pointer takes such points.
        [C3ScriptFunction("camera.screen")]
        private float2? ScreenOf(float2 point, double? height)
        {
            if (!Camera.TryGetComponent(out UnityEngine.Camera screen)) return null;
            float y = height is { } given ? (float)given : Camera.Ground?.Height(point.x, point.y) ?? 0f;
            Vector3 seen = screen.WorldToViewportPoint(new Vector3(point.x, y, point.y));
            return seen.z <= 0 ? null : new float2(seen.x, 1 - seen.y);
        }

        // Covers the screen, HUD included, with a colour ("#rrggbb", black
        // when left out) at an opacity from 0, none, to 1.
        [C3ScriptFunction("screen.fade")]
        private void Fade(double opacity, string? color)
        {
            Staged("screen.fade");
            UnitControlView hud = Hud;
            Color shade = Color.black;
            if (color != null && !ColorUtility.TryParseHtmlString(color, out shade))
                throw new C3LuaException($"screen.fade: {color} is no colour; give \"#rrggbb\".");
            shade.a = Mathf.Clamp01((float)opacity);
            hud.SetFade(shade);
            faded = shade.a > 0f;
        }

        // Shows or hides the interface, as its key does.
        [C3ScriptFunction("screen.interface")]
        private void ShowInterface(bool shown)
        {
            Staged("screen.interface");
            UnitControlView hud = Hud;
            if (hud.HudHidden == !shown) return;
            hud.ToggleHud();
            hidHud = !shown;
        }

        // The interface's parts screen.part names, each by the name its
        // element has in every interface (C3UiQuery): the unit panel, the
        // selection's information in it, its commands, the minimap, the
        // resources bar, the status stack at the left, the build line and
        // the messages; and the order markers drawn on the ground.
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly (string Part, string Selector)[] PartSelectors =
        {
            ("panel", "hud-selection"), ("selection", "hud-selection/info"), ("commands", "hud-selection/commands"),
            ("minimap", "minimap"), ("resources", "resources"), ("status", "left-hud"), ("build", "hud-build"),
            ("messages", "hud-messages"), ("scores", "minimap/.c3-minimap-header")
        };

        // A hidden part's own display and visibility, which showing it gives back.
        private readonly Dictionary<VisualElement, (StyleEnum<DisplayStyle> Display, StyleEnum<Visibility> Visibility)> partStyles = new();

        [C3Runtime.C3ProcessShared("constant table")]
        internal static readonly string[] Parts =
            { "panel", "selection", "commands", "minimap", "resources", "status", "build", "messages", "scores", "orders" };

        private IEnumerable<VisualElement> PartElements(string name)
        {
            foreach ((string part, string selector) in PartSelectors)
            {
                if (part != name) continue;
                // The messages stand in two places, under the chat while it is lifted over the panel.
                if (part == "messages")
                {
                    if (HudRoot is { } root)
                        foreach (VisualElement each in root.Query<VisualElement>(selector).ToList())
                            yield return each;
                }
                else if (new C3UI.Scripting.C3UiQuery(() => HudRoot).Named(selector) is { } element) yield return element;
                yield break;
            }
            throw new C3LuaException($"screen.part: no part is named {name}; the parts are {string.Join(", ", Parts)}.");
        }

        // Shows or hides one part of the interface (Parts), the rest as it is.
        [C3ScriptFunction("screen.part")]
        private void ShowPart(string name, bool shown)
        {
            Staged("screen.part");
            if (name == "orders")
            {
                if (view.Orders() is not { feedback: { } feedback }) throw new C3LuaException("screen.part: this match draws no order markers.");
                feedback.MarkersHidden = !shown;
            }
            else
                foreach (VisualElement part in PartElements(name))
                {
                    if (!shown)
                    {
                        if (!partStyles.ContainsKey(part)) partStyles[part] = (part.style.display, part.style.visibility);
                        part.style.display = DisplayStyle.None;
                        part.style.visibility = Visibility.Hidden;
                    }
                    else if (partStyles.Remove(part, out var kept))
                    {
                        part.style.display = kept.Display;
                        part.style.visibility = kept.Visibility;
                    }
                }
            if (shown) hiddenParts.Remove(name);
            else hiddenParts.Add(name);
        }

        // Shows or hides the markers over the world: deposit icons and the
        // rings under units, as photo mode's Markers does.
        [C3ScriptFunction("screen.markers")]
        private void ShowMarkers(bool shown)
        {
            Staged("screen.markers");
            Hud.MarkersHidden = !shown;
            if (Client.World.GetExistingSystemManaged<C3Objects.C3SelectionSystem>() is { } rings) rings.MarkersHidden = !shown;
            hidMarkers = !shown;
        }

        // Draws the fog over what the player does not see, or none, as
        // Ctrl+F does in a match with cheats; a replay's is replay.fog.
        [C3ScriptFunction("screen.fog")]
        private void ShowFog(bool shown)
        {
            Staged("screen.fog");
            Client.Players.ShowFog(shown ? null : false);
            hidFog = !shown;
        }

        // A combat presentation made since screen.smoke (a replay's rebuild) draws the same smoke.
        private void KeepSmoke()
        {
            if (!smoked || client is not { State: not C3World.WorldSessionState.Disposed } session ||
                session.World.GetExistingSystemManaged<C3ReplicaCombatPresentationSystem>() is not { } combat || combat == smokedOn) return;
            combat.Smoke = smoke;
            smokedOn = combat;
        }

        // The longest a script may stretch the smoke's life and its size.
        internal const double MostSmoke = 4;

        // Makes gun smoke linger lifetime times as long and draw scale times
        // as large, as a film's heavier smoke; 1 and 1 give the game's. The
        // shot, its flash and its sound keep their timing.
        [C3ScriptFunction("screen.smoke")]
        private void Smoke(double lifetime, double scale)
        {
            Staged("screen.smoke");
            if (!(lifetime > 0 && lifetime <= MostSmoke && scale > 0 && scale <= MostSmoke))
                throw new C3LuaException($"screen.smoke takes a lifetime and a scale above 0, up to {MostSmoke}.");
            if (Client.World.GetExistingSystemManaged<C3ReplicaCombatPresentationSystem>() is not { } combat)
                throw new C3LuaException("screen.smoke: this match draws no combat.");
            smoke = ((float)lifetime, (float)scale);
            combat.Smoke = smoke;
            smokedOn = combat;
            smoked = lifetime != 1 || scale != 1;
        }

        // A line of text on the game's Message scroll at the top of the
        // screen, HUD or not; nil or "" takes it away.
        [C3ScriptFunction("screen.caption")]
        private void Caption(string? text)
        {
            Staged("screen.caption");
            UnitControlView hud = Hud;
            if (string.IsNullOrEmpty(text))
            {
                caption?.RemoveFromHierarchy();
                return;
            }
            caption ??= new C3UI.Controls.C3Message
            {
                name = "screen-caption",
                style = { position = Position.Absolute, left = 0, right = 0, top = Length.Percent(8), alignItems = Align.Center }
            };
            caption.Text = text;
            hud.ShowOverScreen(caption);
        }

        // Shows the game's cursor where input.pointer puts the pointer, over
        // the interface, as a player's would show; hidden by default.
        [C3ScriptFunction("screen.cursor")]
        private void ShowCursorPart(bool shown)
        {
            Staged("screen.cursor");
            // Over a match's HUD, else over the interface's front panel (the main menu's).
            UnitControlView? hud = view.Hud() is { } shownHud && shownHud != null ? shownHud : null;
            // Under the menu's own root, which a recording moves to its panel, never the panel's tree.
            VisualElement? front = hud == null ? UiPanels?.Invoke().FirstOrDefault()?.Q<C3UI.Controls.C3ControlsRoot>() : null;
            if (hud == null && front == null) _ = Hud;
            // The window's own cursor stays where the player's mouse left it: it hides meanwhile.
            UnityEngine.Cursor.visible = !shown;
            if (!shown)
            {
                cursor?.RemoveFromHierarchy();
                return;
            }
            C3Runtime.C3Process game = process ?? throw new C3LuaException("This runtime has no cursor.");
            cursors ??= new C3GameCursorSet(game, game.Install.ResolveGameRoot());
            if (cursors.Drawn(C3GameCursorKind.Default) is not { } drawn) throw new C3LuaException("screen.cursor: the game has no cursor.");
            cursor ??= new VisualElement
            {
                name = "screen-cursor", pickingMode = PickingMode.Ignore,
                style = { position = Position.Absolute, width = drawn.Texture.width, height = drawn.Texture.height, backgroundImage = drawn.Texture }
            };
            cursor.userData = drawn.Hotspot;
            if (hud != null) hud.ShowOverScreen(cursor);
            else if (cursor.parent != front) front!.Add(cursor);
            ShowCursor();
        }

        private void ShowCursor()
        {
            if (cursor?.parent is not { } root || root.contentRect.width <= 0) return;
            // The cursor the game shows for what the pointer is over (a
            // gather, an attack), as the window's would show it.
            if (process?.Cursor is { Texture: { } shown } game && cursor.style.backgroundImage.value.texture != shown)
            {
                cursor.style.backgroundImage = shown;
                cursor.style.width = shown.width;
                cursor.style.height = shown.height;
                cursor.userData = game.Hotspot;
            }
            // Over the menus nothing keeps it on top: a list opened later would cover it.
            if (root.name != "screen-over") cursor.BringToFront();
            Vector2 hotspot = cursor.userData is Vector2 given ? given : Vector2.zero;
            cursor.style.left = pointer.x * root.contentRect.width - hotspot.x;
            cursor.style.top = pointer.y * root.contentRect.height - hotspot.y;
        }

        // Moves the game's pointer, as a player's mouse does, to a point
        // of the screen as camera.screen gives one, with the left
        // and right buttons held as given; a press and a release in two
        // calls make a click.
        [C3ScriptFunction("input.pointer")]
        private void Pointer(float2 at, bool left, bool right)
        {
            Staged("input.pointer");
            if (!(at.x >= 0 && at.x <= 1 && at.y >= 0 && at.y <= 1))
                throw new C3LuaException("input.pointer takes a point within the view, 0 to 1 each way.");
            pointer = at;
            UnityEngine.Camera? screen = view.Screen();
            Vector2 size = screen != null ? new Vector2(screen.pixelWidth, screen.pixelHeight) : new Vector2(Screen.width, Screen.height);
            // The held keys go with each pointer state, as a player's keyboard reports with its mouse.
            Driver().Keys(new List<UnityEngine.InputSystem.Key>(held).ToArray());
            Vector2 pixel = new(at.x * size.x, (1 - at.y) * size.y);
            Driver().Pointer(pixel, left, right);
            pressedAt = left || right ? pixel : null;
            ShowCursor();
        }

        // Turns the mouse wheel where the pointer stands, by notches: up
        // (above 0) as a player turns it to zoom in, over the map or the minimap.
        [C3ScriptFunction("input.wheel")]
        private void Wheel(double notches)
        {
            Staged("input.wheel");
            UnityEngine.Camera? screen = view.Screen();
            Vector2 size = screen != null ? new Vector2(screen.pixelWidth, screen.pixelHeight) : new Vector2(Screen.width, Screen.height);
            Vector2 at = new(pointer.x * size.x, (1 - pointer.y) * size.y);
            Driver().Pointer(at, scroll: (float)notches * 120f);
        }

        // Gives the camera, the screen and the interface back as they were
        // before a script took them.
        internal void ReleaseScreen()
        {
            nextFrame = null;
            ReleaseCamera();
            HoldSimulation();
            ClearScreen();
        }

        // Takes the script's fade, caption, cursor and image away and shows
        // the interface, its parts, markers and fog as they were: a failed
        // script's hold leaves the editor bar and the player's cursor free.
        internal void ClearScreen()
        {
            if (hidFog && client is { State: not C3World.WorldSessionState.Disposed }) client.Players.ShowFog(null);
            hidFog = false;
            if (smoked && client is { State: not C3World.WorldSessionState.Disposed } &&
                client.World.GetExistingSystemManaged<C3ReplicaCombatPresentationSystem>() is { } combat) combat.Smoke = (1f, 1f);
            smoked = false;
            smoke = (1f, 1f);
            smokedOn = null;
            ReleaseSky();
            caption?.RemoveFromHierarchy();
            if (cursor?.parent != null) UnityEngine.Cursor.visible = true;
            cursor?.RemoveFromHierarchy();
            image?.RemoveFromHierarchy();
            if (shown != null) Object.Destroy(shown);
            shown = null;
            if (view.Hud() is not { } hud || hud == null) return;
            hud.PausePaperHidden = false;
            if (faded) hud.SetFade(Color.clear);
            faded = false;
            if (hidHud && hud.HudHidden) hud.ToggleHud();
            hidHud = false;
            if (hidMarkers)
            {
                hud.MarkersHidden = false;
                if (client is { State: not C3World.WorldSessionState.Disposed } &&
                    client.World.GetExistingSystemManaged<C3Objects.C3SelectionSystem>() is { } rings) rings.MarkersHidden = false;
            }
            hidMarkers = false;
            foreach (string name in new List<string>(hiddenParts))
                try
                {
                    ShowPart(name, true);
                }
                catch (C3LuaException exception)
                {
                    Debug.LogWarning("C3 script: a part stays hidden: " + exception.Message);
                }
            hiddenParts.Clear();
            partStyles.Clear();
        }

        // Joins a runtime that serves no match yet (a scenario's before its first).
        internal void Join(C3ScriptHost runtime, C3ScriptSets runtimeSets, C3Runtime.C3Process game)
        {
            host = runtime;
            sets = runtimeSets;
            process = game;
        }

        // Serves no match until Serve is called again (a scenario between matches).
        // The HUD of the match this runtime serves, if it shows one.
        internal UnitControlView? ShownHud => view.Hud() is { } hud && hud != null ? hud : null;

        internal void Detach()
        {
            ReleaseScreen();
            Release();
            caption = null;
            cursor = null;
            DisposeQueries();
            client = null;
            view = new C3ClientView();
        }
    }
}
