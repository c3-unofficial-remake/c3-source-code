// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

#ifndef C3PLATFORM_H
#define C3PLATFORM_H

#include <stdint.h>

// The static build, linked into the launcher, exports nothing.
#if defined(C3PLATFORM_STATIC)
#define C3PLATFORM_API
#elif defined(_WIN32)
#define C3PLATFORM_API __declspec(dllexport)
#else
#define C3PLATFORM_API __attribute__((visibility("default")))
#endif

#ifdef __cplusplus
extern "C" {
#endif

// Every function exists on every platform. Where a platform has no such
// thing it does nothing and returns 0 (or -1 where 0 is an answer), so the
// caller never needs to know which platform it runs on to stay safe.
// Window, display and gesture calls are the main thread's unless a
// comment says otherwise.

// --- Window ---------------------------------------------------------------

typedef struct c3platform_rect {
    double x, y, width, height;
} c3platform_rect;

// A frame change for the player's window. Positions are Unity's, relative
// to the window's display; sizes are the client's, in pixels.
typedef struct c3platform_frame_request {
    // 1 moves and sizes the window as below; 0 only puts the frame back
    // around the window where it is.
    int32_t place;
    int32_t x, y, width, height;
    // Unity's position of the window now, relative to its display.
    int32_t unity_x, unity_y;
    // Windows, without place: a client this size is fullscreen and keeps
    // no frame.
    int32_t display_width, display_height;
    // macOS: where the window's top-left goes, in the screen's points with
    // the origin at the bottom left (c3platform_window_center gave it).
    double corner_x, corner_y;
} c3platform_frame_request;

// What a frame change did, for the log.
typedef struct c3platform_frame_result {
    int64_t window;
    // Windows: the style before and after; 0 when it needed no change.
    int64_t style_before, style_after;
    // The window's frame before and after: pixels on Windows and X11,
    // points on macOS.
    c3platform_rect before, after;
} c3platform_frame_result;

// The player window in front with focus (Windows, macOS). 1 when it took
// the foreground; macOS answers whether it had a window.
C3PLATFORM_API int32_t c3platform_window_activate(void);

// Windows: lets another process take the foreground this one holds. 1
// when granted.
C3PLATFORM_API int32_t c3platform_window_grant_foreground(int32_t process);

// Windows and X11 put the frame back and, with place, move and size the
// window in the same change; macOS sizes the content and places the
// top-left at the corner inside the screen's visible frame, animated.
// 1 when it worked.
C3PLATFORM_API int32_t c3platform_window_frame(const c3platform_frame_request* request,
                                               c3platform_frame_result* result);

// macOS: the titled window centred at a content size in pixels, without
// an animation. corner gets where its top-left was, in the screen's points;
// scale the window's backing scale. 1 when it worked.
C3PLATFORM_API int32_t c3platform_window_center(int32_t width, int32_t height, double* corner_x,
                                                double* corner_y, double* scale,
                                                c3platform_frame_result* result);

// Whether the player window is minimized: 1 yes, 0 no, -1 where it cannot
// tell (native Wayland, no window yet). X11 keeps a connection of its own
// open once asked.
C3PLATFORM_API int32_t c3platform_window_minimized(void);

// macOS: the application's presentation options (NSApplicationPresentationOptions).
C3PLATFORM_API uint64_t c3platform_window_presentation(void);
C3PLATFORM_API void c3platform_window_set_presentation(uint64_t options);

// macOS: where a fullscreen window's content and the pointer are, in the
// screen's points, origin at the bottom left.
typedef struct c3platform_screen_area {
    c3platform_rect content;
    c3platform_rect screen;
    // The screen's top safe-area inset, under a camera housing.
    double safe_top;
    double pointer_x, pointer_y;
} c3platform_screen_area;

// 1 when the window has a screen.
C3PLATFORM_API int32_t c3platform_window_screen_area(c3platform_screen_area* area);

// --- Display --------------------------------------------------------------

// Physical pixels per logical point on the window's display, or the main
// display's without a window; 0 where the platform has no such scale.
C3PLATFORM_API float c3platform_display_scale(void);

// macOS: the window's display and the pixel size of its current mode's
// backing store. 0 without one.
C3PLATFORM_API uint32_t c3platform_display_current(int32_t* width, int32_t* height);

// macOS: the widest native mode of a display, in pixels; 0 without one.
C3PLATFORM_API int32_t c3platform_display_native(uint32_t display, int32_t* width, int32_t* height);

// --- macOS trackpad gestures ---------------------------------------------

// What arrived since the previous read. Scroll is in backing pixels, in
// AppKit's sign: positive x scrolls toward the left of the content,
// positive y toward its top, so content following the fingers moves by
// (x, -y) in a y-up screen. Precise scroll is a trackpad's two-finger
// scroll; wheel scroll is in lines, from a wheel, a Magic Mouse or a
// smoothing utility.
typedef struct c3platform_gestures {
    float precise_scroll_x;
    float precise_scroll_y;
    float wheel_scroll_x;
    float wheel_scroll_y;
    // The pinch's scale factor minus one: positive spreads the fingers.
    float magnification;
    // Degrees, counterclockwise positive, past a small dead zone at the
    // start of each rotation.
    float rotation;
    int32_t precise_scroll_events;
    int32_t wheel_scroll_events;
    // Rotations that ended after turning past the dead zone.
    int32_t rotation_ends;
    // Two-finger double taps (the system's smart zoom).
    int32_t smart_zooms;
    // Presses that went on to a force click, and seconds since the latest
    // (negative without one), so a read long after it can drop it.
    int32_t force_clicks;
    float force_click_age;
    // Two-finger scroll that began with Option held, which orbits instead
    // of panning: the fingers' own motion in backing pixels, y up, whatever
    // the scroll direction setting. A scroll keeps the kind it began with
    // through its momentum, so Option pressed or released mid-swipe waits
    // for the next one.
    float orbit_x;
    float orbit_y;
    int32_t orbit_events;
} c3platform_gestures;

// Starts watching the application's events; 1 when watching. Repeated
// calls are harmless.
C3PLATFORM_API int32_t c3platform_gestures_start(void);

// Copies and clears what arrived since the previous read.
C3PLATFORM_API void c3platform_gestures_read(c3platform_gestures* gestures);

C3PLATFORM_API void c3platform_gestures_stop(void);

// Plays a trackpad haptic: AppKit's NSHapticFeedbackPattern (0 generic,
// 1 alignment, 2 level change). Only Force Touch trackpads have one.
C3PLATFORM_API void c3platform_haptic(int32_t pattern);

// --- Windows touchpad contacts -------------------------------------------

// A precision touchpad's fingers, read through Raw Input as HID digitizer
// reports by a window of the reading thread's own, so nothing done with
// the player window's messages can take them.

typedef struct c3platform_contacts c3platform_contacts;

typedef struct c3platform_contact {
    int32_t id;
    // Millimetres from the touchpad's corner.
    float x, y;
} c3platform_contact;

// One whole frame of a touchpad's reports.
typedef struct c3platform_contact_frame {
    // The input message's time, in milliseconds.
    int32_t time;
    // The touching, confident fingers written; at most the capacity.
    int32_t count;
    // The surface pressed down.
    int32_t pressed;
    // One of this process's windows was in front.
    int32_t in_front;
} c3platform_contact_frame;

// Opens the reader on the calling thread, which must then read. NULL with
// the system's error when Raw Input refused the touchpad.
C3PLATFORM_API c3platform_contacts* c3platform_contacts_open(int32_t* error);

// Blocks until a frame is whole and writes it: 1, or 0 once quit. The
// opening thread only.
C3PLATFORM_API int32_t c3platform_contacts_read(c3platform_contacts* contacts, c3platform_contact_frame* frame,
                                                c3platform_contact* touching, int32_t capacity);

// Makes the reading thread's read return 0. Any thread.
C3PLATFORM_API void c3platform_contacts_quit(c3platform_contacts* contacts);

// Unregisters the touchpad and frees the reader. The opening thread only.
C3PLATFORM_API void c3platform_contacts_close(c3platform_contacts* contacts);

// --- Windows wheel messages -----------------------------------------------

// The player window's wheel messages, gathered by a procedure that wraps
// Unity's: Windows names the sending device only while its message is
// being handled.
typedef struct c3platform_wheel_event {
    int32_t time;
    // In WHEEL_DELTA units, Windows' sign.
    int32_t delta;
    // The message source's device type (INPUT_MESSAGE_DEVICE_TYPE).
    int32_t device_type;
    int32_t horizontal;
    // Control was held.
    int32_t control;
} c3platform_wheel_event;

// Wraps the player window's procedure once the window exists: 1 when it
// is wrapped, 0 while it is not there yet. Unity still receives every
// message.
C3PLATFORM_API int32_t c3platform_wheel_start(void);

// Copies and clears what arrived since the previous read, oldest first;
// returns how many. Past the capacity, or the buffer's own, the oldest go.
C3PLATFORM_API int32_t c3platform_wheel_read(c3platform_wheel_event* events, int32_t capacity);

// Gives the window Unity's procedure back: 1, or 0 when another procedure
// wraps it now and the hook stays.
C3PLATFORM_API int32_t c3platform_wheel_stop(void);

// --- Process --------------------------------------------------------------

// The process's resident memory, in bytes; 0 when unknown.
C3PLATFORM_API int64_t c3platform_resident_bytes(void);

// Restricts a file to its owner (rw-------): 0, or the system's error.
// Windows keeps the data folder to its user already and returns 0.
C3PLATFORM_API int32_t c3platform_owner_only(const char* path);

// A path with every link resolved, as UTF-8: its length, or -1 (also on
// Windows, which has no such call here).
C3PLATFORM_API int32_t c3platform_real_path(const char* path, char* resolved, int32_t capacity);

// Windows: for a GUI-subsystem program started from a console, attaches
// to that console and points stdout and stderr at it where nothing
// redirects them. 1 when it attached; 0 when both are redirected, the
// parent has no console, or elsewhere.
C3PLATFORM_API int32_t c3platform_console_attach_parent(void);

// Ends this process at once with the exit code: no handler, finalizer or
// library teardown runs, so whatever must outlive it is closed first.
C3PLATFORM_API void c3platform_process_exit(int32_t code);

// Waits for input to be readable or at its end: 1, 0 on timeout or
// interruption, -1 on error or on Windows.
C3PLATFORM_API int32_t c3platform_input_wait(int32_t descriptor, int32_t milliseconds);

// Windows: the calling thread, for another thread to cancel its blocking
// reads; NULL elsewhere. Close it on the same thread.
C3PLATFORM_API void* c3platform_thread_open(void);
C3PLATFORM_API void c3platform_thread_cancel_io(void* thread);
C3PLATFORM_API void c3platform_thread_close(void* thread);

// Replaces the process with another program: argv and envp end with NULL,
// envp whole. Returns only on failure, with the system's error; Windows
// returns -1 without trying.
C3PLATFORM_API int32_t c3platform_exec(const char* path, char* const* argv, char* const* envp);

// --- Dialogs --------------------------------------------------------------

// Windows: a modal message box without an owner, with the error icon or
// the information one. 1 once closed, 0 where it could not show.
C3PLATFORM_API int32_t c3platform_message(const char* title, const char* text, int32_t error);

// Windows: the shell's folder picker without an owner, the calling thread
// a single-threaded apartment or none yet. The picked folder as UTF-8: its
// length; 0 when the user cancels; the failing HRESULT, which is negative,
// when no dialog opened or the folder does not fit. -1 elsewhere.
C3PLATFORM_API int32_t c3platform_pick_folder(char* folder, int32_t capacity);

#ifdef __cplusplus
}
#endif

#endif
