// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using UnityEngine;

namespace C3Runtime
{
    // The player window's frame, for the splash-sized start: Unity's -popupwindow opens it without one on
    // Windows and X11, and those platforms put it back once the splash
    // closes; macOS keeps its titled frame so AppKit's responder and
    // fullscreen mouse handling stay intact, and only centres and places
    // the window. Each call says whether it worked and logs the window
    // before and after. The calls themselves are c3platform's (C3Platform).
    internal static class C3WindowFrame
    {
        // macOS: the titled window centred at the splash's content size,
        // without changing styleMask; corner is where its top-left was, in
        // the screen's points.
        internal static bool CenterSplash(Vector2Int size, out Vector2 corner)
        {
            corner = default;
            if (Application.platform != RuntimePlatform.OSXPlayer) return false;
            try
            {
                if (!C3Platform.WindowCenter(size.x, size.y, out double x, out double y, out double scale,
                        out C3Platform.FrameResult result))
                    return false;
                corner = new Vector2((float)x, (float)y);
                Debug.Log($"C3 window: macOS splash, frame {result.Before} to {result.After}, scale {scale}");
                return true;
            }
            catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
            {
                Debug.LogWarning($"C3 window: the splash window could not be centred: {exception.Message}");
                return false;
            }
        }

        // The frame back around the window as it is. Cheap where nothing
        // changed; Windows calls it every windowed frame.
        internal static bool Restore()
        {
            if (Application.platform is not (RuntimePlatform.WindowsPlayer or RuntimePlatform.LinuxPlayer)) return false;
            DisplayInfo display = Screen.mainWindowDisplayInfo;
            return Frame(new C3Platform.FrameRequest { DisplayWidth = display.width, DisplayHeight = display.height },
                "the frame could not be restored");
        }

        // The frame back with the window's client at the size and the window
        // at the position, in one change, so it never resizes in one place and
        // then jumps to another. The position is Unity's, relative to the
        // window's display; macOS takes its own corner from CenterSplash.
        internal static bool Place(Vector2Int position, Vector2Int size, Vector2 corner)
        {
            if (Application.platform is not (RuntimePlatform.WindowsPlayer or RuntimePlatform.LinuxPlayer
                or RuntimePlatform.OSXPlayer)) return false;
            Vector2Int unity = Screen.mainWindowPosition;
            return Frame(new C3Platform.FrameRequest
            {
                Place = 1, X = position.x, Y = position.y, Width = size.x, Height = size.y,
                UnityX = unity.x, UnityY = unity.y, CornerX = corner.x, CornerY = corner.y
            }, "the window could not be placed");
        }

        private static bool Frame(C3Platform.FrameRequest request, string failure)
        {
            try
            {
                bool done = C3Platform.WindowFrame(request, out C3Platform.FrameResult result);
                // Windows answers with a window only when its frame changed.
                if (result.Window != 0 || done && Application.platform == RuntimePlatform.OSXPlayer)
                    Debug.Log(FrameLog(request, result));
                return done;
            }
            catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
            {
                Debug.LogWarning($"C3 window: {failure}: {exception.Message}");
                return false;
            }
        }

        private static string FrameLog(C3Platform.FrameRequest request, C3Platform.FrameResult result) =>
            Application.platform switch
            {
                RuntimePlatform.WindowsPlayer => $"C3 window: style 0x{result.StyleBefore:X} to 0x{result.StyleAfter:X}, " +
                    $"window {result.Before} to {result.After}, client {request.Width}x{request.Height}",
                RuntimePlatform.LinuxPlayer => $"C3 window: X11 window 0x{result.Window:X} at {result.Before.X:0},{result.Before.Y:0} " +
                    $"{Screen.width}x{Screen.height} decorated" + (request.Place != 0 ? $" to {result.After}" : ""),
                _ => $"C3 window: macOS placed, frame {result.Before} to {result.After} (animated), " +
                    $"corner {request.CornerX:0},{request.CornerY:0}"
            };

        // The window in front with focus, once as it first shows; never
        // topmost, so later focus changes stay the user's. Windows grants it
        // while the launcher's AllowSetForegroundWindow holds. Linux keeps
        // the window manager's default.
        internal static bool Activate()
        {
            if (Application.platform is not (RuntimePlatform.WindowsPlayer or RuntimePlatform.OSXPlayer)) return false;
            try
            {
                bool activated = C3Platform.WindowActivate();
                Debug.Log(Application.platform == RuntimePlatform.WindowsPlayer
                    ? $"C3 window: foreground {(activated ? "taken" : "refused")}"
                    : $"C3 window: macOS activated{(activated ? "" : ", no window")}");
                return activated;
            }
            catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
            {
                Debug.LogWarning($"C3 window: the window could not be activated: {exception.Message}");
                return false;
            }
        }

        // Whether the player window is minimized, where the platform says:
        // Windows and macOS every call, X11 at most once per configured
        // interval over a connection of its own. Null where it cannot tell
        // (native Wayland, no window yet).
        internal sealed class Minimized
        {
            internal const double X11IntervalSeconds = 1;
            private bool unavailable;
            private double nextX11;
            private bool? x11;

            internal bool? Read(double now)
            {
                if (unavailable) return null;
                try
                {
                    switch (Application.platform)
                    {
                        case RuntimePlatform.WindowsPlayer:
                        case RuntimePlatform.OSXPlayer:
                            return C3Platform.WindowMinimized();
                        case RuntimePlatform.LinuxPlayer:
                            if (now < nextX11) return x11;
                            nextX11 = now + X11IntervalSeconds;
                            return x11 = C3Platform.WindowMinimized();
                        default:
                            unavailable = true;
                            return null;
                    }
                }
                catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
                {
                    unavailable = true;
                    Debug.LogWarning($"C3 window: minimized state unavailable: {exception.Message}");
                    return null;
                }
            }
        }

        // macOS: AppKit's presentation options for the Dock and menu bar.
        [Flags]
        private enum MacPresentationOptions : ulong
        {
            AutoHideDock = 1 << 0,
            HideDock = 1 << 1,
            AutoHideMenuBar = 1 << 2,
            HideMenuBar = 1 << 3,
            AutoHideToolbar = 1 << 11
        }

        private const MacPresentationOptions MacHiddenBars =
            MacPresentationOptions.HideDock | MacPresentationOptions.HideMenuBar;
        private const MacPresentationOptions MacBarOptions = MacHiddenBars | MacPresentationOptions.AutoHideDock |
            MacPresentationOptions.AutoHideMenuBar | MacPresentationOptions.AutoHideToolbar;
        internal struct MacFullscreenPresentation
        {
            private MacPresentationOptions? windowedBars;
            private bool barsOverridden;

            internal void Update(FullScreenMode mode)
            {
                bool windowed = mode == FullScreenMode.Windowed;
                if (windowed && windowedBars.HasValue && !barsOverridden) return;
                if (!windowed && !Application.isFocused) return;

                var options = (MacPresentationOptions)C3Platform.WindowPresentation();
                MacPresentationOptions bars = options & MacBarOptions;
                if (windowed)
                {
                    // AppKit may have restored its own options on leaving a fullscreen Space.
                    if (barsOverridden && bars == MacHiddenBars)
                    {
                        bars = windowedBars.GetValueOrDefault();
                        C3Platform.WindowSetPresentation((ulong)((options & ~MacBarOptions) | bars));
                    }
                    windowedBars = bars;
                    barsOverridden = false;
                }
                else if (bars != MacHiddenBars)
                {
                    C3Platform.WindowSetPresentation((ulong)((options & ~MacBarOptions) | MacHiddenBars));
                    barsOverridden = true;
                }
            }
        }

        internal static Vector2 EdgeScrollPosition(Vector2 position)
        {
            if (Application.platform != RuntimePlatform.OSXPlayer || !Screen.fullScreen || !Application.isFocused)
                return position;
            return C3Platform.WindowScreenArea(out C3Platform.ScreenArea area)
                ? EdgeScrollPosition(position, area, new Vector2Int(Screen.width, Screen.height))
                : position;
        }

        // The pointer over the content of a fullscreen macOS window, in
        // Unity's pixels, from AppKit's points: Unity can stop receiving
        // mouse events in the strip above the content, so a pointer there
        // reads as at the content's top edge.
        internal static Vector2 EdgeScrollPosition(Vector2 position, C3Platform.ScreenArea area, Vector2Int output)
        {
            C3Platform.Rect content = area.Content, display = area.Screen;
            double left = Math.Max(content.X, display.X);
            double right = Math.Min(content.Right, display.Right);
            double bottom = Math.Max(content.Y, display.Y);
            double top = Math.Min(content.Top, display.Top - area.SafeTop);
            if (left >= right || bottom >= top) return position;

            double y = area.PointerY <= display.Top ? Math.Min(area.PointerY, top) : area.PointerY;
            return new Vector2((float)((area.PointerX - left) / (right - left) * output.x),
                (float)((y - bottom) / (top - bottom) * output.y));
        }
    }
}
