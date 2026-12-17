// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

#if UNITY_STANDALONE_WIN && !UNITY_EDITOR
using System;
using System.Threading;
using C3Runtime;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;

namespace C3Terrain
{
    // A precision touchpad's fingers, which c3platform reads through Raw
    // Input as HID digitizer reports (C3Platform). A window and thread of
    // their own receive them, so nothing Unity does with its window's
    // messages can take them; they count only while one of the process's
    // windows is in front.
    //
    // Windows makes every two-finger tap a right click as it lifts. A double
    // tap is the touchpad's own gesture, so neither of its right clicks
    // reaches the game. A quick tap's waits until no second tap can follow,
    // then arrives; any other tap's passes at once.
    //
    // A press of the button with two fingers is the left button to Windows
    // here, so it is hidden from the game until the fingers decide it: held
    // still it right-clicks as it lets go, moved together it is the left drag
    // Windows meant, and pinched or turned it is the gesture's alone.
    internal sealed class C3WindowsTouchpadContacts : IDisposable
    {
        // Milliseconds after a tap's lift that a right click is that tap's.
        private const int TapClickMilliseconds = 300;

        // Milliseconds a button Windows pressed while two fingers touch stays
        // hidden waiting for the contacts to tell their press.
        private const int PressWaitMilliseconds = 100;

        private enum PressState { None, Held, Dragged, Released, Clicked }

        // Milliseconds after a quick tap's lift that its right click waits.
        private const int HeldClickMilliseconds = (int)(C3ContactGestures.DoubleTapGapSeconds * 1000) + 50;

        // Fingers a frame can hold; precision touchpads report five.
        private const int ContactCapacity = 32;

        private readonly object gate = new();
        private readonly C3ContactGestures recognizer;
        private readonly ManualResetEventSlim ready = new();
        private readonly C3TouchContact[] frame = new C3TouchContact[ContactCapacity];
        // The reader's lifetime, under readerGate: the thread opens and
        // closes it, Dispose asks it to quit.
        private readonly object readerGate = new();
        private IntPtr reader;
        private bool quitting;
        private Thread? thread;
        private int lastTouchTime;
        private volatile bool touched;

        // The last quick tap, numbered from one, and the last two-finger
        // press, likewise; under gate.
        private int tapNumber;
        private int tapTime;
        private bool tapDoubled;
        private int pressNumber;
        private PressState pressState;
        private volatile bool twoFingers;

        // The main thread's: the last tap whose right click was taken, a
        // quick tap's held one, and whether a press is being hidden or a held
        // one replayed.
        private int handledTap;
        private int? heldTap;
        private int heldUntil;
        private bool hiding;
        private bool replaying;
        private bool releasePending;
        // The press the main thread acted on last, whether Windows' buttons
        // are hidden for one, and those buttons as Windows has them.
        private int seenPress;
        private PressState seenState;
        private bool pressHiding;
        private int? pressWaitUntil;
        private bool windowsLeft;
        private bool windowsRight;

        private C3WindowsTouchpadContacts(C3ContactGestures recognizer) => this.recognizer = recognizer;

        public static C3WindowsTouchpadContacts Create() => new(new C3ContactGestures());

        public void Start()
        {
            thread = new Thread(Run) { IsBackground = true, Name = "Touchpad contacts" };
            thread.Start();
            ready.Wait(1000);
            InputSystem.onEvent += FilterTapClick;
            InputSystem.onBeforeUpdate += ReleaseHeldClick;
        }

        // Before the scripting runtime shuts down: the thread unregisters the
        // touchpad, destroys its window and ends, so no managed code is left
        // running on it.
        public void Dispose()
        {
            if (thread == null)
            {
                return;
            }

            InputSystem.onEvent -= FilterTapClick;
            InputSystem.onBeforeUpdate -= ReleaseHeldClick;

            lock (readerGate)
            {
                quitting = true;
                if (reader != IntPtr.Zero)
                {
                    C3Platform.ContactsQuit(reader);
                }
            }

            if (!thread.Join(1000))
            {
                Debug.LogWarning("The touchpad contacts thread did not end within a second of quitting");
            }

            thread = null;
        }

        public C3ContactGesture Take()
        {
            lock (gate)
            {
                return recognizer.Take();
            }
        }

        // Whether fingers touched a touchpad that reports them within the
        // given milliseconds of a message's time. The two threads see their
        // messages in either order, so a touch after the message counts too.
        public bool TouchedWithin(int time, int milliseconds) =>
            touched && unchecked(time - Volatile.Read(ref lastTouchTime)) < milliseconds;

        private (int Number, int Time, bool Doubled) LastTap()
        {
            lock (gate)
            {
                return (tapNumber, tapTime, tapDoubled);
            }
        }

        private (int Number, PressState State) LastPress()
        {
            lock (gate)
            {
                return (pressNumber, pressState);
            }
        }

        // A right press Windows made from a tap is hidden from every reader
        // of the mouse until its release.
        private void FilterTapClick(InputEventPtr eventPtr, InputDevice device)
        {
            if (device is not Mouse mouse || !(eventPtr.IsA<StateEvent>() || eventPtr.IsA<DeltaStateEvent>()) ||
                !mouse.rightButton.ReadValueFromEvent(eventPtr, out float value))
            {
                return;
            }

            bool down = mouse.rightButton.IsValueConsideredPressed(value);
            if (down && replaying)
            {
                replaying = false;
                return;
            }

            FilterPress(eventPtr, mouse);

            if (down && !hiding && !mouse.rightButton.isPressed)
            {
                (int number, int time, bool doubled) = LastTap();
                int since = unchecked(Environment.TickCount - time);
                if (number != handledTap && since is > -100 and < TapClickMilliseconds)
                {
                    handledTap = number;
                    hiding = true;
                    if (!doubled)
                    {
                        heldTap = number;
                        heldUntil = unchecked(time + HeldClickMilliseconds);
                    }
                }
            }

            if (!hiding)
            {
                return;
            }

            if (down)
            {
                mouse.rightButton.WriteValueIntoEvent(0f, eventPtr);
            }
            else
            {
                hiding = false;
            }
        }

        // Windows' buttons while two fingers press: hidden, and remembered.
        private void FilterPress(InputEventPtr eventPtr, Mouse mouse)
        {
            bool hasLeft = mouse.leftButton.ReadValueFromEvent(eventPtr, out float left);
            bool hasRight = mouse.rightButton.ReadValueFromEvent(eventPtr, out float right);
            windowsLeft = hasLeft ? mouse.leftButton.IsValueConsideredPressed(left) : windowsLeft;
            windowsRight = hasRight ? mouse.rightButton.IsValueConsideredPressed(right) : windowsRight;
            if (!pressHiding && (windowsLeft || windowsRight) && twoFingers &&
                !mouse.leftButton.isPressed && !mouse.rightButton.isPressed)
            {
                // Windows can tell its button before the contacts thread has
                // read the report that pressed it.
                pressHiding = true;
                pressWaitUntil = unchecked(Environment.TickCount + PressWaitMilliseconds);
            }

            if (!pressHiding)
            {
                return;
            }

            if (hasLeft)
            {
                mouse.leftButton.WriteValueIntoEvent(0f, eventPtr);
            }

            if (hasRight)
            {
                mouse.rightButton.WriteValueIntoEvent(0f, eventPtr);
            }
        }

        // Acts on what the contacts decided a press was.
        private void ResolvePress(Mouse mouse)
        {
            (int number, PressState state) = LastPress();
            if (number != seenPress || state != seenState)
            {
                seenPress = number;
                seenState = state;
                switch (state)
                {
                    case PressState.Held:
                        pressHiding = true;
                        pressWaitUntil = null;
                        break;
                    case PressState.Dragged:
                        pressHiding = false;
                        InputSystem.QueueStateEvent(mouse, Buttons(mouse, windowsLeft, windowsRight));
                        break;
                    case PressState.Clicked:
                        replaying = true;
                        releasePending = true;
                        InputSystem.QueueStateEvent(mouse, Buttons(mouse, false, true));
                        return;
                }
            }

            if (pressHiding && seenState is PressState.Released or PressState.Clicked && !windowsLeft && !windowsRight)
            {
                pressHiding = false;
            }

            if (pressHiding && pressWaitUntil is int until && unchecked(Environment.TickCount - until) >= 0)
            {
                // No press came of it: Windows' buttons are the game's after all.
                pressHiding = false;
                pressWaitUntil = null;
                InputSystem.QueueStateEvent(mouse, Buttons(mouse, windowsLeft, windowsRight));
            }
        }

        // A held right click arrives once no second tap followed: pressed in
        // one update and released in the next, as a real click is.
        private void ReleaseHeldClick()
        {
            if (InputState.currentUpdateType != InputUpdateType.Dynamic || Mouse.current is not Mouse mouse)
            {
                return;
            }

            if (releasePending)
            {
                releasePending = false;
                InputSystem.QueueStateEvent(mouse, Buttons(mouse, mouse.leftButton.isPressed, false));
                return;
            }

            ResolvePress(mouse);
            if (releasePending)
            {
                return;
            }

            if (heldTap is not int held || unchecked(Environment.TickCount - heldUntil) < 0)
            {
                return;
            }

            heldTap = null;
            (int number, _, bool doubled) = LastTap();
            if (number != held && doubled)
            {
                return;
            }

            replaying = true;
            releasePending = true;
            InputSystem.QueueStateEvent(mouse, Buttons(mouse, mouse.leftButton.isPressed, true));
        }

        private static MouseState Buttons(Mouse mouse, bool left, bool right)
        {
            var state = new MouseState { position = mouse.position.ReadValue() };
            return state.WithButton(MouseButton.Left, left)
                .WithButton(MouseButton.Right, right)
                .WithButton(MouseButton.Middle, mouse.middleButton.isPressed)
                .WithButton(MouseButton.Forward, mouse.forwardButton.isPressed)
                .WithButton(MouseButton.Back, mouse.backButton.isPressed);
        }

        private void Run()
        {
            IntPtr opened = C3Platform.ContactsOpen(out int error);
            bool quit;
            lock (readerGate)
            {
                reader = opened;
                quit = quitting;
            }

            ready.Set();
            if (opened == IntPtr.Zero)
            {
                Debug.LogWarning($"Touchpad contacts are off; touchpad gestures come from its wheel (error {error})");
                return;
            }

            var touching = new C3Platform.Contact[ContactCapacity];
            while (!quit && C3Platform.ContactsRead(opened, out C3Platform.ContactFrame contactFrame, touching))
            {
                try
                {
                    Feed(contactFrame, touching);
                }
                catch (Exception exception)
                {
                    Debug.LogException(exception);
                }
            }

            lock (readerGate)
            {
                reader = IntPtr.Zero;
            }

            C3Platform.ContactsClose(opened);
        }

        private void Feed(C3Platform.ContactFrame contactFrame, C3Platform.Contact[] touching)
        {
            for (int i = 0; i < contactFrame.Count; i++)
            {
                frame[i] = new C3TouchContact(touching[i].Id, new Vector2(touching[i].X, touching[i].Y));
            }

            var contacts = new ReadOnlySpan<C3TouchContact>(frame, 0, contactFrame.Count);
            int time = contactFrame.Time;
            lock (gate)
            {
                recognizer.Feed(contacts, unchecked((uint)time) / 1000d, contactFrame.Pressed != 0);
                if (recognizer.QuickTapped)
                {
                    tapNumber++;
                    tapTime = time;
                    tapDoubled = recognizer.DoubleTapped;
                }

                if (recognizer.PressBegan)
                {
                    pressNumber++;
                    pressState = PressState.Held;
                }

                if (recognizer.PressDragged)
                {
                    pressState = PressState.Dragged;
                }

                if (recognizer.PressReleased)
                {
                    pressState = recognizer.PressClicked ? PressState.Clicked : PressState.Released;
                }

                twoFingers = contacts.Length == 2;
            }

            if (contacts.Length > 0)
            {
                Volatile.Write(ref lastTouchTime, time);
                touched = true;
            }
        }
    }
}
#endif
