// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using UnityEngine;

namespace C3Terrain
{
    internal enum C3GesturePhase { None, Began, Changed, Ended }

    // A finger on a touch surface, in millimetres from its top left corner, y down.
    internal readonly struct C3TouchContact
    {
        public readonly int Id;
        public readonly Vector2 Position;

        public C3TouchContact(int id, Vector2 position)
        {
            Id = id;
            Position = position;
        }
    }

    // What two fingers did since the last C3ContactGestures.Take.
    internal struct C3ContactGesture
    {
        public C3GesturePhase Phase;

        // Millimetres the fingers moved together, y down.
        public Vector2 Pan;

        // The fingers' spacing over what it was: above one they spread.
        public float Scale;

        // Degrees the fingers turned, counterclockwise.
        public float Rotation;

        // The gesture that ended was a turn.
        public bool RotationEnded;

        // Two fingers or more touch the surface now: a glide stops for them,
        // not for the last finger of a lift or the one moving the pointer.
        public bool Touching;

        // Two fingers tapped twice, quickly: the camera's smart zoom, as a
        // macOS trackpad's.
        public bool SmartZoom;

        // Millimetres a second the fingers moved, y down, as the pan that
        // ended let go.
        public Vector2 ReleaseVelocity;
    }

    // Turns the fingers on a touch surface into one gesture at a time. Two
    // fingers pan, pinch or turn, whichever they first do past its dead zone,
    // and keep to it until one lifts, so a turn neither pans nor zooms. More
    // fingers belong to the system's own gestures: nothing counts again until
    // fewer than two touch. Two fingers that lift before any of that, without
    // pressing the surface's button, tapped. Two fingers that press the
    // button click if they hold still, drag if they move together, and pinch
    // or turn as ever: pinching firmly presses it too.
    internal sealed class C3ContactGestures
    {
        // Seconds one finger may be left before a gesture ends: a touchpad
        // loses a finger for a few frames mid-swipe, and lifting two fingers
        // takes one off first.
        internal const float ResumeSeconds = .08f;

        // Seconds of a pan's last motion its release speed comes from.
        internal const float ReleaseVelocitySeconds = .05f;

        // Seconds two fingers rest for a quick tap. A double tap's fingers
        // lift at once; a tap meant as a right click lingers longer.
        internal const float QuickTapSeconds = .12f;

        // Seconds from a quick tap's lift to the next one's touch that make
        // them a double tap; recorded ones came a tenth of a second apart.
        internal const float DoubleTapGapSeconds = .2f;

        // Millimetres both fingers move the same way before they pan. A tap's
        // fingers roll this far as they lift.
        internal const float PanDeadZone = 4f;

        // The natural log of the factor the fingers' spacing changes by
        // before they pinch. A ratio, not millimetres: a turn squeezes
        // fingers held wide apart by as much as a pinch spreads close ones.
        internal const float PinchDeadZone = .3f;

        // Degrees the fingers turn before they turn the view.
        internal const float RotationDeadZone = 10f;

        // Degrees a pinch turns before it proves a turn that began with a
        // squeeze, as it can when held wide; a real pinch turns less.
        internal const float PinchToRotation = 30f;

        private enum Mode { Idle, Undecided, Pan, Pinch, Rotate, Blocked }

        // What a two-finger press of the button became.
        private enum PressKind { Undecided, Drag, Gesture }

        private Mode mode;
        private int firstId;
        private int secondId;
        private Vector2 startFirst;
        private Vector2 startSecond;
        private Vector2 lastFirst;
        private Vector2 lastSecond;
        private bool touching;
        // The zoom this gesture applied, while a pinch.
        private float pinched = 1f;
        // When the two fingers touched, and whether they pressed since.
        private double touchedAt;
        private bool pressedSince;
        // When the last quick tap lifted, while it may start a double tap.
        private double? quickTapAt;
        // When a gesture was left with one finger, while it may resume.
        private double? pausedAt;
        // A pan's recent middles, for its release speed.
        private readonly (double Seconds, Vector2 Middle)[] samples = new (double, Vector2)[16];
        private int sampleCount;
        // The button, and a two-finger press of it.
        private bool buttonDown;
        private bool pressing;
        private PressKind pressKind;
        private C3ContactGesture pending = new() { Scale = 1f };

        // The frame just fed ended a quick tap, or a double tap's second.
        public bool QuickTapped { get; private set; }
        public bool DoubleTapped { get; private set; }

        // The frame just fed pressed the button with two fingers, made that
        // press a drag, or let it go: as a click if it was neither a drag nor
        // a gesture.
        public bool PressBegan { get; private set; }
        public bool PressDragged { get; private set; }
        public bool PressReleased { get; private set; }
        public bool PressClicked { get; private set; }

        // One frame of the surface at seconds on any clock: every finger
        // touching it, and whether its button is down.
        public void Feed(ReadOnlySpan<C3TouchContact> contacts, double seconds, bool pressed)
        {
            QuickTapped = false;
            DoubleTapped = false;
            touching = contacts.Length >= 2;
            Press(contacts, pressed);
            if (contacts.Length != 2)
            {
                if (contacts.Length == 1 && mode is Mode.Pan or Mode.Pinch or Mode.Rotate)
                {
                    pausedAt ??= seconds;
                    if (seconds - pausedAt.Value <= ResumeSeconds)
                    {
                        return;
                    }
                }

                if (mode == Mode.Undecided && contacts.Length < 2)
                {
                    Lifted(seconds, pressed);
                }

                End();
                pausedAt = null;
                mode = contacts.Length > 2 ? Mode.Blocked : Mode.Idle;
                return;
            }

            if (mode == Mode.Blocked)
            {
                return;
            }

            C3TouchContact first = contacts[0];
            C3TouchContact second = contacts[1];
            if (first.Id > second.Id)
            {
                (first, second) = (second, first);
            }

            if (pausedAt != null)
            {
                // The gesture goes on from where the fingers are now, which
                // may be a new one's.
                pausedAt = null;
                firstId = first.Id;
                secondId = second.Id;
                lastFirst = first.Position;
                lastSecond = second.Position;
                sampleCount = 0;
                return;
            }

            if (mode != Mode.Idle && (first.Id != firstId || second.Id != secondId))
            {
                End();
                mode = Mode.Idle;
            }

            if (mode == Mode.Idle)
            {
                firstId = first.Id;
                secondId = second.Id;
                startFirst = lastFirst = first.Position;
                startSecond = lastSecond = second.Position;
                touchedAt = seconds;
                pressedSince = pressed;
                mode = Mode.Undecided;
                return;
            }

            pressedSince |= pressed;
            Vector2 a = first.Position;
            Vector2 b = second.Position;
            if (mode == Mode.Undecided)
            {
                mode = Decide(a, b);
                if (pressing && pressKind == PressKind.Undecided && mode != Mode.Undecided)
                {
                    pressKind = mode == Mode.Pan ? PressKind.Drag : PressKind.Gesture;
                    if (mode == Mode.Pan)
                    {
                        // Fingers moving together with the button down drag.
                        PressDragged = true;
                        mode = Mode.Blocked;
                        return;
                    }
                }

                if (mode != Mode.Undecided)
                {
                    // The dead zone's own motion is not applied.
                    pending.Phase = C3GesturePhase.Began;
                    pinched = 1f;
                    quickTapAt = null;
                    sampleCount = 0;
                    Sample(seconds, a, b);
                    lastFirst = a;
                    lastSecond = b;
                }

                return;
            }

            switch (mode)
            {
                case Mode.Pan:
                    pending.Pan += (a + b - lastFirst - lastSecond) * .5f;
                    Sample(seconds, a, b);
                    break;
                case Mode.Pinch:
                    if (Mathf.Abs(Turn(startFirst, startSecond, a, b)) >= PinchToRotation)
                    {
                        // Its zoom is taken back; it turns from here.
                        pending.Scale /= pinched;
                        mode = Mode.Rotate;
                        break;
                    }

                    float before = Vector2.Distance(lastFirst, lastSecond);
                    if (before > .001f)
                    {
                        float step = Vector2.Distance(a, b) / before;
                        pending.Scale *= step;
                        pinched *= step;
                    }

                    break;
                case Mode.Rotate:
                    pending.Rotation += Turn(lastFirst, lastSecond, a, b);
                    break;
            }

            if (pending.Phase == C3GesturePhase.None)
            {
                pending.Phase = C3GesturePhase.Changed;
            }

            lastFirst = a;
            lastSecond = b;
        }

        public C3ContactGesture Take()
        {
            C3ContactGesture taken = pending;
            taken.Touching = touching;
            pending = new C3ContactGesture { Scale = 1f };
            return taken;
        }

        // Pan counts only motion both fingers share: one finger held while
        // the other moves is a pinch or a turn, though their middle moves.
        private Mode Decide(Vector2 a, Vector2 b)
        {
            Vector2 movedFirst = a - startFirst;
            Vector2 movedSecond = b - startSecond;
            float together = ((movedFirst + movedSecond) * .5f).magnitude - ((movedSecond - movedFirst) * .5f).magnitude;
            float pan = Mathf.Max(together, 0f) / PanDeadZone;
            float spacing = Vector2.Distance(startFirst, startSecond);
            float pinch = spacing > .001f ? Mathf.Abs(Mathf.Log(Vector2.Distance(a, b) / spacing)) / PinchDeadZone : 0f;
            float turn = Mathf.Abs(Turn(startFirst, startSecond, a, b)) / RotationDeadZone;
            float most = Mathf.Max(pan, Mathf.Max(pinch, turn));
            if (most < 1f)
            {
                return Mode.Undecided;
            }

            return most == pan ? Mode.Pan : most == pinch ? Mode.Pinch : Mode.Rotate;
        }

        // Counterclockwise on the surface, whose y points down. Not
        // Vector2.SignedAngle: its arccosine loses the smallest turns.
        private static float Turn(Vector2 fromFirst, Vector2 fromSecond, Vector2 toFirst, Vector2 toSecond)
        {
            Vector2 from = fromSecond - fromFirst;
            Vector2 to = toSecond - toFirst;
            return -Mathf.Atan2(from.x * to.y - from.y * to.x, Vector2.Dot(from, to)) * Mathf.Rad2Deg;
        }

        // A press during a pinch or turn belongs to it. One that stops a
        // swipe ends it and decides afresh from where the fingers are: they
        // rest before pressing to click, and move on together to drag.
        private void Press(ReadOnlySpan<C3TouchContact> contacts, bool pressed)
        {
            PressBegan = false;
            PressDragged = false;
            PressReleased = false;
            PressClicked = false;
            bool down = pressed && !buttonDown;
            bool up = !pressed && buttonDown;
            buttonDown = pressed;
            if (down && contacts.Length == 2)
            {
                pressing = true;
                PressBegan = true;
                if (mode == Mode.Pan)
                {
                    End(glides: false);
                    pausedAt = null;
                    bool inOrder = contacts[0].Id < contacts[1].Id;
                    startFirst = (inOrder ? contacts[0] : contacts[1]).Position;
                    startSecond = (inOrder ? contacts[1] : contacts[0]).Position;
                    mode = Mode.Undecided;
                }

                pressKind = mode is Mode.Pinch or Mode.Rotate ? PressKind.Gesture : PressKind.Undecided;
            }
            else if (up && pressing)
            {
                pressing = false;
                PressReleased = true;
                PressClicked = pressKind == PressKind.Undecided;
            }
        }

        private void Sample(double seconds, Vector2 a, Vector2 b)
        {
            if (sampleCount == samples.Length)
            {
                Array.Copy(samples, 1, samples, 0, samples.Length - 1);
                sampleCount--;
            }

            samples[sampleCount++] = (seconds, (a + b) * .5f);
        }

        // Over the last ReleaseVelocitySeconds of the pan's samples.
        private Vector2 Velocity()
        {
            if (sampleCount < 2)
            {
                return Vector2.zero;
            }

            (double lastAt, Vector2 last) = samples[sampleCount - 1];
            int first = sampleCount - 2;
            while (first > 0 && lastAt - samples[first - 1].Seconds <= ReleaseVelocitySeconds)
            {
                first--;
            }

            double span = lastAt - samples[first].Seconds;
            return span > .005 ? (last - samples[first].Middle) / (float)span : Vector2.zero;
        }

        // Two still fingers lifted: a quick tap if short and never pressed,
        // and the second of a double tap if one came just before.
        private void Lifted(double seconds, bool pressed)
        {
            if (pressedSince || pressed || seconds - touchedAt > QuickTapSeconds)
            {
                quickTapAt = null;
                return;
            }

            QuickTapped = true;
            if (quickTapAt is double before && touchedAt - before <= DoubleTapGapSeconds)
            {
                DoubleTapped = true;
                pending.SmartZoom = true;
                quickTapAt = null;
                return;
            }

            quickTapAt = seconds;
        }

        private void End(bool glides = true)
        {
            if (mode is Mode.Pan or Mode.Pinch or Mode.Rotate)
            {
                pending.Phase = C3GesturePhase.Ended;
                pending.RotationEnded |= mode == Mode.Rotate;
                pending.ReleaseVelocity = mode == Mode.Pan && glides ? Velocity() : Vector2.zero;
            }
        }
    }
}
