// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Runtime;
using UnityEngine;
using UnityEngine.InputSystem;

namespace C3Terrain
{
    // One frame of scrolling and gestures, split by what the camera does with
    // them: a wheel zooms in steps, a touch surface pans, pinches and turns.
    // Every platform's touchpad arrives here in the same units, and the
    // camera reads nothing else (C3TouchpadInput).
    internal struct C3PointerGestures
    {
        // Input System scroll a wheel made.
        public Vector2 Wheel;

        // Where a touchpad's gesture stands: contacts tell it, the system's
        // own gestures report every frame they move as a change.
        public C3GesturePhase Phase;

        // A touchpad made the gestures below, not a wheel.
        public bool Touchpad;

        // Screen pixels, y up, that the map under the pointer follows.
        public Vector2 Pan;

        // Screen pixels, y up, the fingers moved in a swipe begun with Alt,
        // which turns the camera as an Alt+middle drag of the same motion.
        public Vector2 Orbit;

        // The pinch's scale factor minus one: positive spreads the fingers.
        public float Pinch;

        // Degrees the fingers turned, counterclockwise.
        public float Rotation;

        // The fingers lifted after a turn.
        public bool RotationEnded;

        // A two-finger double tap.
        public bool SmartZoom;
    }

    public enum C3TrackpadHaptic { Generic, Alignment, LevelChange }

    // Trackpad input beyond the camera's own gestures: macOS force clicks
    // and haptics, and the Windows player's touchpad fingers and wheel. The
    // process has one (C3Process.Trackpad). It runs while the Touchpad
    // setting is on; off, nothing of it hooks the platform and a touchpad
    // is a plain mouse.
    public sealed class C3Trackpad : IDisposable
    {
        // A force click older than this belongs to an earlier press.
        private const double ForceClickLifetime = 0.25;

        private readonly C3Settings settings;
        private readonly C3TouchpadInput.Library library = new();
        private readonly C3TrackpadShares shares;
        private double forceClickAt = double.NegativeInfinity;

        private C3Trackpad(C3Settings settings)
        {
            this.settings = settings;
            shares = new C3TrackpadShares(() => C3TouchpadInput.ReadSystemGestures(library));
        }

        public bool Running { get; private set; }

        // A pinch the interface never sees as a wheel (macOS): its spread
        // since the previous frame, the same to every reader in a frame.
        // Windows sends a touchpad pinch to the interface as Ctrl+wheel.
        public float InterfacePinch => Running ? shares.InterfacePinch(Time.frameCount) : 0f;

        // Whether the latest scroll came from a trackpad's precise scrolling
        // rather than a wheel, as the macOS library saw it; null where none
        // tells (other platforms, the setting off).
        public bool? ScrollIsPrecise => Running ? shares.ScrollIsPrecise(Time.frameCount) : null;

        internal C3TouchpadInput.NativeGestures TakeCameraGestures() =>
            Running ? shares.TakeCamera(Time.frameCount) : default;

        public static C3Trackpad Create(C3Settings settings)
        {
            var trackpad = new C3Trackpad(settings);
            settings.Changed += trackpad.Follow;
            trackpad.Follow();
            return trackpad;
        }

        public void Dispose()
        {
            settings.Changed -= Follow;
            Stop();
        }

        private void Follow()
        {
            bool wanted = settings.Current.Touchpad;
            if (wanted && !Running)
            {
                Start();
            }
            else if (!wanted && Running)
            {
                Stop();
            }
        }

#if UNITY_STANDALONE_WIN && !UNITY_EDITOR
        internal C3WindowsTouchpadContacts? Contacts { get; private set; }

        internal C3TouchpadInput.WindowsWheel? Wheel { get; private set; }

        private void Start()
        {
            Contacts = C3WindowsTouchpadContacts.Create();
            Wheel = new C3TouchpadInput.WindowsWheel(Contacts);
            Contacts.Start();
            Running = true;
        }

        // The reverse of Start's build order.
        private void Stop()
        {
            Running = false;
            Wheel?.Dispose();
            Contacts?.Dispose();
            Wheel = null;
            Contacts = null;
        }
#else
        private void Start() => Running = true;

        private void Stop()
        {
            if (Running)
            {
                C3TouchpadInput.StopNative(library);
            }

            Running = false;
            forceClickAt = double.NegativeInfinity;
            shares.Clear();
        }
#endif

        // Whether a press went on to a force click just now. Reading clears
        // it, so a click nobody took never fires on a later press.
        public bool TakeForceClick()
        {
            bool fresh = Time.realtimeSinceStartupAsDouble - forceClickAt <= ForceClickLifetime;
            forceClickAt = double.NegativeInfinity;
            return fresh;
        }

        // A Force Touch trackpad's tap under the fingers.
        public void Haptic(C3TrackpadHaptic pattern) => C3TouchpadInput.Haptic(library, pattern);

        internal void ReportForceClick(double at) => forceClickAt = at;
    }

    // Reading the macOS library clears it, and two readers want it: the
    // camera takes everything, the interface's minimaps take the pinch,
    // whether or not the other runs. A share nobody took last frame is stale
    // and dropped, so a reader that starts late gets no burst.
    internal sealed class C3TrackpadShares
    {
        private readonly Func<C3TouchpadInput.NativeGestures> read;
        private C3TouchpadInput.NativeGestures camera;
        private int cameraFrame = int.MinValue;
        private float interfacePending;
        private float interfaceShown;
        private int interfaceFrame = int.MinValue;
        private bool? precise;

        public C3TrackpadShares(Func<C3TouchpadInput.NativeGestures> read) => this.read = read;

        public C3TouchpadInput.NativeGestures TakeCamera(int frame)
        {
            Pull(frame);
            C3TouchpadInput.NativeGestures taken = camera;
            camera = default;
            cameraFrame = frame;
            return taken;
        }

        public float InterfacePinch(int frame)
        {
            if (frame != interfaceFrame)
            {
                Pull(frame);
                interfaceShown = interfacePending;
                interfacePending = 0f;
                interfaceFrame = frame;
            }

            return interfaceShown;
        }

        // AppKit sees an event before Unity's input update delivers it, so
        // the scroll being handled is among those read by now.
        public bool? ScrollIsPrecise(int frame)
        {
            Pull(frame);
            return precise;
        }

        public void Clear()
        {
            precise = null;
            camera = default;
            interfacePending = 0f;
            interfaceShown = 0f;
        }

        private void Pull(int frame)
        {
            if (frame - cameraFrame > 1)
            {
                camera = default;
            }

            if (frame - interfaceFrame > 1)
            {
                interfacePending = 0f;
            }

            C3TouchpadInput.NativeGestures fresh = read();
            if (fresh.PreciseScrollEvents > 0)
            {
                precise = true;
            }
            else if (fresh.WheelScrollEvents > 0)
            {
                precise = false;
            }

            interfacePending = (1f + interfacePending) * (1f + fresh.Magnification) - 1f;
            camera.PreciseScrollX += fresh.PreciseScrollX;
            camera.PreciseScrollY += fresh.PreciseScrollY;
            camera.WheelScrollX += fresh.WheelScrollX;
            camera.WheelScrollY += fresh.WheelScrollY;
            camera.Magnification = (1f + camera.Magnification) * (1f + fresh.Magnification) - 1f;
            camera.Rotation += fresh.Rotation;
            camera.PreciseScrollEvents += fresh.PreciseScrollEvents;
            camera.WheelScrollEvents += fresh.WheelScrollEvents;
            camera.RotationEnds += fresh.RotationEnds;
            camera.SmartZooms += fresh.SmartZooms;
            if (fresh.ForceClicks > 0)
            {
                camera.ForceClickAge = fresh.ForceClickAge;
            }

            camera.ForceClicks += fresh.ForceClicks;
            camera.OrbitX += fresh.OrbitX;
            camera.OrbitY += fresh.OrbitY;
            camera.OrbitEvents += fresh.OrbitEvents;
        }
    }

    // Tells a trackpad's scrolling from a wheel's. On macOS the c3platform
    // library (Native/c3platform/README.md) knows it for every event, along with
    // pinch and rotate, which Unity's Input System never delivers. A Windows
    // player asks Windows which device sent each wheel message: a precision
    // touchpad scrolls with wheel messages and pinches with Ctrl+wheel ones.
    // Everywhere else, and for scroll neither saw, all scroll is a wheel's
    // and zooms: a smooth or high-resolution wheel scrolls in fractions just
    // like a touchpad.
    internal sealed class C3TouchpadInput
    {
        // Windows' unit for one wheel notch.
        private const float WheelDelta = 120f;

        // Screen pixels a notch's worth of touchpad scroll pans.
        private const float PixelsPerWheelDelta = 50f / WheelDelta;

        // A notch's worth of Ctrl+wheel from a touchpad pinch.
        private const float PinchPerWheelDelta = .2f / WheelDelta;

        // Windows' device type for a precision touchpad's input.
        private const int TouchpadDevice = 0x10;

        // Milliseconds after a touchpad's wheel message that a whole notch
        // still belongs to its swipe.
        private const int TouchpadRunMilliseconds = 250;

        // Screen pixels a millimetre of two fingers' travel pans.
        private const float PixelsPerMillimetre = 8f;

        // Contacts carry no momentum, unlike the system's own scrolling: a
        // pan let go faster than this many pixels a second glides on, its
        // speed falling by e every GlideTimeConstant seconds until below
        // GlideStopSpeed.
        internal const float GlideStartSpeed = 150f;
        private const float GlideTimeConstant = .25f;
        private const float GlideStopSpeed = 15f;

        // A frame longer than this, as after a stall, counts as this long.
        private const float LongestFrame = .1f;

        // Native scroll from a frame where Unity reported none: AppKit can
        // see an event before Unity's input update delivers it.
        private NativeGestures carried;
        private readonly Func<NativeGestures>? nativeOverride;
        private readonly Func<C3ContactGesture>? contactsOverride;
        private double? lastRead;
        private Vector2 panSpeed;
        private bool gliding;
        // The contact pan, and its glide, turn the camera: Alt was down as it began.
        private bool orbiting;

        // nativeOverride: a test's stand-in for the library; onlyThisWindow:
        // a test's stand-in for the Windows hook; contactsOverride: for the
        // Windows touchpad's fingers.
        internal C3TouchpadInput(Func<NativeGestures>? nativeOverride = null, bool onlyThisWindow = Native.OnlyThisWindow,
            Func<C3ContactGesture>? contactsOverride = null)
        {
            this.nativeOverride = nativeOverride;
            this.onlyThisWindow = onlyThisWindow;
            this.contactsOverride = contactsOverride;
        }

        // The Windows hook sees only the player window's messages, so its
        // scroll needs no confirmation from Unity, which may not report a
        // horizontal wheel at all.
        private readonly bool onlyThisWindow;

        // Every frame, so a gesture made while the camera ignores input does
        // not arrive later. A force click goes to trackpad.
        public C3PointerGestures Read(Vector2 scroll, double now, C3Trackpad? trackpad)
        {
            float deltaTime = lastRead is double last ? Mathf.Clamp((float)(now - last), 0f, LongestFrame) : 0f;
            lastRead = now;
            if (trackpad is { Running: false })
            {
                carried = default;
                gliding = false;
                return new C3PointerGestures { Wheel = scroll };
            }

            C3PointerGestures gestures = ReadSystem(scroll, now, trackpad);
            bool moved = gestures.Pan != Vector2.zero || gestures.Orbit != Vector2.zero ||
                gestures.Pinch != 0f || gestures.Rotation != 0f;
            gestures.Touchpad = moved || gestures.SmartZoom || gestures.RotationEnded;
            gestures.Phase = gestures.RotationEnded ? C3GesturePhase.Ended :
                moved ? C3GesturePhase.Changed : C3GesturePhase.None;
            AddContacts(ref gestures, contactsOverride?.Invoke() ?? Native.ReadContacts(trackpad), deltaTime);
            return gestures;
        }

        private void AddContacts(ref C3PointerGestures gestures, C3ContactGesture contacts, float deltaTime)
        {
            if (contacts.SmartZoom)
            {
                gestures.SmartZoom = true;
                gestures.Touchpad = true;
            }

            if (contacts.Phase != C3GesturePhase.None)
            {
                // A swipe begun with Alt orbits, as the macOS library's does.
                if (contacts.Phase == C3GesturePhase.Began)
                {
                    orbiting = Keyboard.current?.altKey.isPressed == true;
                }

                // Fingers moving down the surface move the map down the screen.
                Vector2 pan = new Vector2(contacts.Pan.x, -contacts.Pan.y) * PixelsPerMillimetre;
                if (orbiting)
                {
                    gestures.Orbit += pan;
                }
                else
                {
                    gestures.Pan += pan;
                }

                gestures.Pinch = (1f + gestures.Pinch) * contacts.Scale - 1f;
                gestures.Rotation += contacts.Rotation;
                gestures.RotationEnded |= contacts.RotationEnded;
                gestures.Phase = contacts.Phase;
                gestures.Touchpad = true;
                panSpeed = new Vector2(contacts.ReleaseVelocity.x, -contacts.ReleaseVelocity.y) * PixelsPerMillimetre;
                gliding = contacts.Phase == C3GesturePhase.Ended && panSpeed.magnitude >= GlideStartSpeed;
            }
            else if (gliding && !contacts.Touching)
            {
                if (orbiting)
                {
                    gestures.Orbit += panSpeed * deltaTime;
                }
                else
                {
                    gestures.Pan += panSpeed * deltaTime;
                }

                gestures.Touchpad = true;
                panSpeed *= Mathf.Exp(-deltaTime / GlideTimeConstant);
                gliding = panSpeed.magnitude >= GlideStopSpeed;
            }
            else
            {
                gliding = false;
            }
        }

        // The system's own touchpad gestures and the wheel.
        private C3PointerGestures ReadSystem(Vector2 scroll, double now, C3Trackpad? trackpad)
        {
            C3PointerGestures gestures = default;
            NativeGestures native = nativeOverride?.Invoke() ?? Native.Read(trackpad);
            gestures.Pinch = native.Magnification;
            gestures.Rotation = native.Rotation;
            gestures.RotationEnded = native.RotationEnds > 0;
            gestures.SmartZoom = native.SmartZooms > 0;
            if (native.ForceClicks > 0 && native.ForceClickAge >= 0f)
            {
                trackpad?.ReportForceClick(now - native.ForceClickAge);
            }

            float panX = native.PreciseScrollX + carried.PreciseScrollX;
            float panY = native.PreciseScrollY + carried.PreciseScrollY;
            int precise = native.PreciseScrollEvents + carried.PreciseScrollEvents;
            Vector2 orbit = new(native.OrbitX + carried.OrbitX, native.OrbitY + carried.OrbitY);
            int orbits = native.OrbitEvents + carried.OrbitEvents;
            bool pinched = native.Magnification != 0f || carried.Magnification != 0f;

            carried = default;
            if (onlyThisWindow)
            {
                // Applied now; kept only to mark Unity's scroll for these
                // messages, which may come a frame late and must not zoom.
                carried.PreciseScrollEvents = native.PreciseScrollEvents;
                carried.Magnification = native.Magnification;
            }
            else if (scroll == Vector2.zero)
            {
                // Native scroll counts only when Unity saw scroll too, since
                // the editor also reports scroll over its other windows; a
                // frame's worth waits for Unity to catch up.
                carried.PreciseScrollX = native.PreciseScrollX;
                carried.PreciseScrollY = native.PreciseScrollY;
                carried.PreciseScrollEvents = native.PreciseScrollEvents;
                carried.OrbitX = native.OrbitX;
                carried.OrbitY = native.OrbitY;
                carried.OrbitEvents = native.OrbitEvents;
                // Applied already; kept only to mark Unity's late scroll.
                carried.Magnification = native.Magnification;
                return gestures;
            }

            // A Windows touchpad pinch is Ctrl+wheel that Unity reports as scroll.
            if (precise + orbits == 0 && !pinched)
            {
                gestures.Wheel = scroll;
            }

            if (precise > 0)
            {
                gestures.Pan = new Vector2(panX, -panY);
            }

            if (orbits > 0)
            {
                gestures.Orbit = orbit;
            }

            return gestures;
        }

        internal static void Haptic(Library library, C3TrackpadHaptic pattern) => Native.Haptic(library, (int)pattern);

        // The macOS library's gestures since the last read; none elsewhere.
        internal static NativeGestures ReadSystemGestures(Library library) => Native.ReadLibrary(library);

        internal static void StopNative(Library library) => Native.Stop(library);

        // Whether the macOS library's gesture monitor runs, or the library
        // is missing; its owner is the process's one C3Trackpad.
        internal sealed class Library
        {
            internal bool Started;
            internal bool Unavailable;
        }

        // Whether a Windows wheel message came from a touchpad. Windows rarely
        // says so: it synthesizes a precision touchpad's wheel messages and
        // reports their source as unavailable or a mouse. A mouse wheel turns
        // in whole notches; a touchpad scrolls in fractions of one, and
        // sideways, and a whole notch amid that scrolling is still the swipe.
        internal static bool IsTouchpadWheel(int deviceType, bool horizontal, int delta, int time, ref int? lastTouchpadTime)
        {
            int sinceTouchpad = lastTouchpadTime is int last ? unchecked(time - last) : int.MaxValue;
            bool touchpad = deviceType == TouchpadDevice || horizontal || delta % (int)WheelDelta != 0 ||
                sinceTouchpad is >= 0 and < TouchpadRunMilliseconds;
            if (touchpad)
            {
                lastTouchpadTime = time;
            }

            return touchpad;
        }

        // Adds a touchpad's wheel message, in Windows' units and signs, as
        // AppKit reports the same motion: fingers moving right and down
        // scroll positive under natural scrolling.
        internal static void AddTouchpadWheel(ref NativeGestures gestures, bool horizontal, int delta, bool control)
        {
            if (control && !horizontal)
            {
                gestures.Magnification += delta * PinchPerWheelDelta;
                return;
            }

            if (horizontal)
            {
                gestures.PreciseScrollX -= delta * PixelsPerWheelDelta;
            }
            else
            {
                gestures.PreciseScrollY += delta * PixelsPerWheelDelta;
            }

            gestures.PreciseScrollEvents++;
        }

        // c3platform's gestures (C3Platform.Gestures) and the Windows
        // touchpad's wheel, in one shape.
        internal struct NativeGestures
        {
            public float PreciseScrollX;
            public float PreciseScrollY;
            public float WheelScrollX;
            public float WheelScrollY;
            public float Magnification;
            public float Rotation;
            public int PreciseScrollEvents;
            public int WheelScrollEvents;
            public int RotationEnds;
            public int SmartZooms;
            public int ForceClicks;
            public float ForceClickAge;
            public float OrbitX;
            public float OrbitY;
            public int OrbitEvents;
        }

        private static class Native
        {
#if UNITY_STANDALONE_OSX || UNITY_EDITOR_OSX
            public const bool OnlyThisWindow = false;

            public static C3ContactGesture ReadContacts(C3Trackpad? trackpad) => default;

            public static NativeGestures Read(C3Trackpad? trackpad) => trackpad?.TakeCameraGestures() ?? default;

            public static NativeGestures ReadLibrary(Library library)
            {
                NativeGestures gestures = default;
                if (library.Unavailable)
                {
                    return gestures;
                }

                try
                {
                    if (!library.Started)
                    {
                        library.Started = C3Platform.GesturesStart();
                        if (!library.Started)
                        {
                            return gestures;
                        }
                    }

                    C3Platform.GesturesRead(out C3Platform.Gestures read);
                    gestures = FromPlatform(read);
                }
                catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
                {
                    library.Unavailable = true;
                    Debug.LogWarning("c3platform is missing; touchpad scrolling is guessed and other trackpad gestures are off: " +
                        exception.Message);
                }

                return gestures;
            }

            public static void Haptic(Library library, int pattern)
            {
                if (library.Started)
                {
                    C3Platform.Haptic(pattern);
                }
            }

            public static void Stop(Library library)
            {
                if (library.Started)
                {
                    C3Platform.GesturesStop();
                    library.Started = false;
                }
            }

            private static NativeGestures FromPlatform(in C3Platform.Gestures read) => new()
            {
                PreciseScrollX = read.PreciseScrollX,
                PreciseScrollY = read.PreciseScrollY,
                WheelScrollX = read.WheelScrollX,
                WheelScrollY = read.WheelScrollY,
                Magnification = read.Magnification,
                Rotation = read.Rotation,
                PreciseScrollEvents = read.PreciseScrollEvents,
                WheelScrollEvents = read.WheelScrollEvents,
                RotationEnds = read.RotationEnds,
                SmartZooms = read.SmartZooms,
                ForceClicks = read.ForceClicks,
                ForceClickAge = read.ForceClickAge,
                OrbitX = read.OrbitX,
                OrbitY = read.OrbitY,
                OrbitEvents = read.OrbitEvents
            };
#elif UNITY_STANDALONE_WIN && !UNITY_EDITOR
            public const bool OnlyThisWindow = true;

            public static NativeGestures Read(C3Trackpad? trackpad) => trackpad?.Wheel?.Read() ?? default;

            public static NativeGestures ReadLibrary(Library library) => default;

            public static C3ContactGesture ReadContacts(C3Trackpad? trackpad) => trackpad?.Contacts?.Take() ?? default;

            public static void Haptic(Library library, int pattern)
            {
            }

            public static void Stop(Library library)
            {
            }
#else
            public const bool OnlyThisWindow = false;

            public static NativeGestures Read(C3Trackpad? trackpad) => default;

            public static NativeGestures ReadLibrary(Library library) => default;

            public static C3ContactGesture ReadContacts(C3Trackpad? trackpad) => default;

            public static void Haptic(Library library, int pattern)
            {
            }

            public static void Stop(Library library)
            {
            }
#endif
        }

#if UNITY_STANDALONE_WIN && !UNITY_EDITOR
        // The player window's wheel messages a touchpad sent, which
        // c3platform gathers between frames from a procedure wrapping the
        // window's (C3Platform). The process has one, on its C3Trackpad.
        // While the touchpad reports its fingers, they make its gestures, and
        // its wheel messages, momentum included, only mark Unity's scroll as
        // the touchpad's.
        internal sealed class WindowsWheel
        {
            private readonly C3WindowsTouchpadContacts contacts;
            private readonly C3Platform.WheelEvent[] events = new C3Platform.WheelEvent[256];
            private bool hooked;
            private int? lastTouchpadTime;
            private int? lastFingersTime;
            private bool disposed;

            public WindowsWheel(C3WindowsTouchpadContacts contacts)
            {
                this.contacts = contacts;
            }

            // Wraps the player window's procedure once it exists; Unity still
            // receives every message.
            public NativeGestures Read()
            {
                if (disposed)
                {
                    return default;
                }

                if (!hooked)
                {
                    hooked = C3Platform.WheelStart();
                    if (!hooked)
                    {
                        return default;
                    }
                }

                NativeGestures gestures = default;
                int count = C3Platform.WheelRead(events);
                for (int i = 0; i < count; i++)
                {
                    Add(ref gestures, events[i]);
                }

                return gestures;
            }

            // Gives the window Unity's procedure back.
            public void Dispose()
            {
                disposed = true;
                if (!hooked)
                {
                    return;
                }

                if (!C3Platform.WheelStop())
                {
                    Debug.LogWarning("The touchpad wheel hook stays on the player window: another procedure wraps it");
                }

                hooked = false;
            }

            private void Add(ref NativeGestures gestures, in C3Platform.WheelEvent wheel)
            {
                bool horizontal = wheel.Horizontal != 0;
                int time = wheel.Time;
                bool touchpad = IsTouchpadWheel(wheel.DeviceType, horizontal, wheel.Delta, time, ref lastTouchpadTime);
                // With fingers down every wheel message is the touchpad's,
                // whole notches too: a pinch sends nothing else. The fingers
                // keep the wheel for as long as its messages keep coming,
                // which covers the system's momentum.
                bool fingers = contacts.TouchedWithin(time, TouchpadRunMilliseconds) ||
                    lastFingersTime is int fingersAt && unchecked(time - fingersAt) is >= 0 and < TouchpadRunMilliseconds;
                if (fingers)
                {
                    lastFingersTime = time;
                    gestures.PreciseScrollEvents++;
                }
                else if (touchpad)
                {
                    AddTouchpadWheel(ref gestures, horizontal, wheel.Delta, wheel.Control != 0);
                }
            }
        }
#endif
    }
}
