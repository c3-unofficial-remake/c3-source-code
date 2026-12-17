// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Runtime.InteropServices;

namespace C3Runtime
{
    // Every operating system call the game makes beyond Unity's own goes
    // through the c3platform library (Native/README.md): one library on
    // every platform, blittable arguments and no callbacks. A function the
    // platform has no such thing for does nothing and answers "none", so
    // callers need no platform check to stay safe; they keep one only where
    // the call should not be made at all.
    internal static class C3Platform
    {
        private const string Library = "c3platform";

        [StructLayout(LayoutKind.Sequential)]
        internal struct Rect
        {
            public double X, Y, Width, Height;

            public double Right => X + Width;
            public double Top => Y + Height;

            public override string ToString() => $"{X:0},{Y:0} {Width:0}x{Height:0}";
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct FrameRequest
        {
            public int Place;
            public int X, Y, Width, Height;
            public int UnityX, UnityY;
            public int DisplayWidth, DisplayHeight;
            public double CornerX, CornerY;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct FrameResult
        {
            public long Window;
            public long StyleBefore, StyleAfter;
            public Rect Before, After;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct ScreenArea
        {
            public Rect Content;
            public Rect Screen;
            public double SafeTop;
            public double PointerX, PointerY;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct Gestures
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

        [StructLayout(LayoutKind.Sequential)]
        internal struct Contact
        {
            public int Id;
            public float X, Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct ContactFrame
        {
            public int Time;
            public int Count;
            public int Pressed;
            public int InFront;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct WheelEvent
        {
            public int Time;
            public int Delta;
            public int DeviceType;
            public int Horizontal;
            public int Control;
        }

        // --- Window ---

        internal static bool WindowActivate() => c3platform_window_activate() != 0;

        internal static bool WindowGrantForeground(int process) => c3platform_window_grant_foreground(process) != 0;

        internal static bool WindowFrame(FrameRequest request, out FrameResult result) =>
            c3platform_window_frame(ref request, out result) != 0;

        internal static bool WindowCenter(int width, int height, out double cornerX, out double cornerY,
            out double scale, out FrameResult result) =>
            c3platform_window_center(width, height, out cornerX, out cornerY, out scale, out result) != 0;

        // Null where the platform cannot tell.
        internal static bool? WindowMinimized() => c3platform_window_minimized() switch
        {
            1 => true,
            0 => false,
            _ => null
        };

        internal static ulong WindowPresentation() => c3platform_window_presentation();

        internal static void WindowSetPresentation(ulong options) => c3platform_window_set_presentation(options);

        internal static bool WindowScreenArea(out ScreenArea area) => c3platform_window_screen_area(out area) != 0;

        // --- Display ---

        // Zero where the platform has no display scale.
        internal static float DisplayScale() => c3platform_display_scale();

        // Zero without a display.
        internal static uint DisplayCurrent(out int width, out int height) => c3platform_display_current(out width, out height);

        internal static bool DisplayNative(uint display, out int width, out int height) =>
            c3platform_display_native(display, out width, out height) != 0;

        // --- macOS trackpad gestures ---

        internal static bool GesturesStart() => c3platform_gestures_start() != 0;

        internal static void GesturesRead(out Gestures gestures) => c3platform_gestures_read(out gestures);

        internal static void GesturesStop() => c3platform_gestures_stop();

        internal static void Haptic(int pattern) => c3platform_haptic(pattern);

        // --- Windows touchpad contacts ---

        internal static IntPtr ContactsOpen(out int error) => c3platform_contacts_open(out error);

        internal static bool ContactsRead(IntPtr contacts, out ContactFrame frame, Contact[] touching) =>
            c3platform_contacts_read(contacts, out frame, touching, touching.Length) != 0;

        internal static void ContactsQuit(IntPtr contacts) => c3platform_contacts_quit(contacts);

        internal static void ContactsClose(IntPtr contacts) => c3platform_contacts_close(contacts);

        // --- Windows wheel messages ---

        internal static bool WheelStart() => c3platform_wheel_start() != 0;

        internal static int WheelRead(WheelEvent[] events) => c3platform_wheel_read(events, events.Length);

        internal static bool WheelStop() => c3platform_wheel_stop() != 0;

        // --- Process ---

        internal static long ResidentBytes() => c3platform_resident_bytes();

        // Zero, or the system's error.
        internal static int OwnerOnly(string path) => c3platform_owner_only(path);

        // Null where the path does not resolve.
        internal static string? RealPath(string path)
        {
            byte[] resolved = new byte[4096];
            int length = c3platform_real_path(path, resolved, resolved.Length);
            return length < 0 ? null : System.Text.Encoding.UTF8.GetString(resolved, 0, length);
        }

        // Windows: stdout and stderr to the console a GUI-subsystem program
        // was started from, where nothing redirects them.
        internal static bool ConsoleAttachParent() => c3platform_console_attach_parent() != 0;

        // Ends the process at once: nothing that is still open is flushed.
        internal static void ProcessExit(int code) => c3platform_process_exit(code);

        // 1 readable, at its end or failed; 0 after the timeout; -1 on error.
        internal static int InputWait(int descriptor, int milliseconds) => c3platform_input_wait(descriptor, milliseconds);

        internal static IntPtr ThreadOpen() => c3platform_thread_open();

        internal static void ThreadCancelIo(IntPtr thread) => c3platform_thread_cancel_io(thread);

        internal static void ThreadClose(IntPtr thread) => c3platform_thread_close(thread);

        // Returns only on failure, with the system's error. Both arrays end
        // with a zero entry and point at UTF-8 strings.
        internal static int Exec(IntPtr path, IntPtr[] argv, IntPtr[] envp) => c3platform_exec(path, argv, envp);

        // --- Dialogs ---

        internal static bool Message(string title, string text, bool error) => c3platform_message(title, text, error ? 1 : 0) != 0;

        // Null with no failure when the user cancels; with the failing
        // HRESULT when no dialog opened.
        internal static string? PickFolder(out int failure)
        {
            byte[] folder = new byte[TextCapacity];
            int length = c3platform_pick_folder(folder, folder.Length);
            failure = Math.Min(length, 0);
            return length > 0 ? System.Text.Encoding.UTF8.GetString(folder, 0, length) : null;
        }

        // A Windows path at its longest, as UTF-8.
        private const int TextCapacity = 32767 * 3 + 1;

        [DllImport(Library)]
        private static extern int c3platform_window_activate();

        [DllImport(Library)]
        private static extern int c3platform_window_grant_foreground(int process);

        [DllImport(Library)]
        private static extern int c3platform_window_frame(ref FrameRequest request, out FrameResult result);

        [DllImport(Library)]
        private static extern int c3platform_window_center(int width, int height, out double cornerX,
            out double cornerY, out double scale, out FrameResult result);

        [DllImport(Library)]
        private static extern int c3platform_window_minimized();

        [DllImport(Library)]
        private static extern ulong c3platform_window_presentation();

        [DllImport(Library)]
        private static extern void c3platform_window_set_presentation(ulong options);

        [DllImport(Library)]
        private static extern int c3platform_window_screen_area(out ScreenArea area);

        [DllImport(Library)]
        private static extern float c3platform_display_scale();

        [DllImport(Library)]
        private static extern uint c3platform_display_current(out int width, out int height);

        [DllImport(Library)]
        private static extern int c3platform_display_native(uint display, out int width, out int height);

        [DllImport(Library)]
        private static extern int c3platform_gestures_start();

        [DllImport(Library)]
        private static extern void c3platform_gestures_read(out Gestures gestures);

        [DllImport(Library)]
        private static extern void c3platform_gestures_stop();

        [DllImport(Library)]
        private static extern void c3platform_haptic(int pattern);

        [DllImport(Library)]
        private static extern IntPtr c3platform_contacts_open(out int error);

        [DllImport(Library)]
        private static extern int c3platform_contacts_read(IntPtr contacts, out ContactFrame frame,
            [Out] Contact[] touching, int capacity);

        [DllImport(Library)]
        private static extern void c3platform_contacts_quit(IntPtr contacts);

        [DllImport(Library)]
        private static extern void c3platform_contacts_close(IntPtr contacts);

        [DllImport(Library)]
        private static extern int c3platform_wheel_start();

        [DllImport(Library)]
        private static extern int c3platform_wheel_read([Out] WheelEvent[] events, int capacity);

        [DllImport(Library)]
        private static extern int c3platform_wheel_stop();

        [DllImport(Library)]
        private static extern long c3platform_resident_bytes();

        [DllImport(Library)]
        private static extern int c3platform_owner_only([MarshalAs(UnmanagedType.LPUTF8Str)] string path);

        [DllImport(Library)]
        private static extern int c3platform_real_path([MarshalAs(UnmanagedType.LPUTF8Str)] string path,
            [Out] byte[] resolved, int capacity);

        [DllImport(Library)]
        private static extern int c3platform_console_attach_parent();

        [DllImport(Library)]
        private static extern void c3platform_process_exit(int code);

        [DllImport(Library)]
        private static extern int c3platform_input_wait(int descriptor, int milliseconds);

        [DllImport(Library)]
        private static extern IntPtr c3platform_thread_open();

        [DllImport(Library)]
        private static extern void c3platform_thread_cancel_io(IntPtr thread);

        [DllImport(Library)]
        private static extern void c3platform_thread_close(IntPtr thread);

        [DllImport(Library)]
        private static extern int c3platform_exec(IntPtr path, IntPtr[] argv, IntPtr[] envp);

        [DllImport(Library)]
        private static extern int c3platform_message([MarshalAs(UnmanagedType.LPUTF8Str)] string title,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string text, int error);

        [DllImport(Library)]
        private static extern int c3platform_pick_folder([Out] byte[] folder, int capacity);
    }
}
