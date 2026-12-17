# c3platform

Every operating system call the game and its launcher make beyond Unity's
and .NET's own, behind one flat C interface for P/Invoke
(`include/c3platform.h`); both bind it in one place, `C3Platform`, and
import no system library themselves. The game loads the shared library
from its plugins; the launcher links a static build of the same sources
into its NativeAOT executable.
Every function exists on every platform: where a platform has no such
thing it does nothing and answers "none", so the one library loads the
same everywhere.

| Area | Windows | macOS | Linux |
| --- | --- | --- | --- |
| Window frame, place and focus for the splash-sized start; minimized state | Unity's window by class | AppKit | X11, XWayland too |
| Display scale | per-window DPI | backing scale | none |
| macOS presentation options, fullscreen edge scrolling, panel density | none | AppKit, CoreGraphics | none |
| Touchpad | precision touchpad fingers through Raw Input, wheel messages by sending device | trackpad gestures and haptics | none |
| Process | resident memory, cancelling a thread's console read, granting the foreground to another process, attaching to the parent's console, exiting at once | resident memory, path resolution, owner-only files, waiting on standard input, replacing the process, exiting at once | the same as macOS |
| Dialogs | the shell's message box and folder picker | none: the launcher runs `osascript` | none: the launcher runs `zenity` or `kdialog` |

The macOS trackpad side reports pinch, two-finger rotate, an Option-held
two-finger orbit, smart zoom (a two-finger double tap), force click, and
whether a scroll came from a trackpad rather than a wheel or a Magic
Mouse. A trackpad scrolls under two fingers and a Magic Mouse under one;
the fingers come from the trackpad's gesture events. It watches the
application's own events through an AppKit local monitor and passes every
event on unchanged; to see the fingers, it lets the windows' content views
take indirect touches. The camera reads it every frame while the Touchpad
setting is on; turning it off stops the monitor.

The Windows touchpad reads a precision touchpad's HID reports on a thread
and message-only window of its own, so nothing Unity does with its
window's messages can take them, and wraps the player window's procedure
to learn which device sent each wheel message. Neither calls back into the
game: the game reads what they gathered.

Linux opens libX11 at first use, so a machine without it or a native
Wayland session still loads the library; there the window calls answer
"none". It links only system libraries and ships no licences.

Build with `python Native/build.py c3platform [--install]`, or the Linux
container; prerequisites and outputs are in [Native](../README.md).
