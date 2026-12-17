// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

#include "c3platform.h"

#include <dlfcn.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>

// X11 (XWayland too), loaded at first use so a machine without libX11 or a
// session without a display still loads the library. Xlib's own types,
// declared here as the ABI has them, so the build needs no X11 headers.
typedef void Display;
typedef unsigned long XWindow;
typedef unsigned long Atom;

static struct {
    int tried, loaded;
    Display* (*OpenDisplay)(const char*);
    int (*CloseDisplay)(Display*);
    XWindow (*DefaultRootWindow)(Display*);
    Atom (*InternAtom)(Display*, const char*, int);
    int (*QueryTree)(Display*, XWindow, XWindow*, XWindow*, XWindow**, unsigned int*);
    int (*GetWindowProperty)(Display*, XWindow, Atom, long, long, int, Atom, Atom*, int*, unsigned long*,
                             unsigned long*, unsigned char**);
    int (*ChangeProperty)(Display*, XWindow, Atom, Atom, int, int, const unsigned char*, int);
    int (*TranslateCoordinates)(Display*, XWindow, XWindow, int, int, int*, int*, XWindow*);
    int (*MoveResizeWindow)(Display*, XWindow, int, int, unsigned int, unsigned int);
    int (*Flush)(Display*);
    int (*Free)(void*);
} x;

static int LoadX11(void) {
    if (x.tried) return x.loaded;
    x.tried = 1;
    void* library = dlopen("libX11.so.6", RTLD_LAZY | RTLD_LOCAL);
    if (library == NULL) return 0;
#define BIND(name) \
    if ((*(void**)&x.name = dlsym(library, "X" #name)) == NULL) return 0;
    BIND(OpenDisplay)
    BIND(CloseDisplay)
    BIND(DefaultRootWindow)
    BIND(InternAtom)
    BIND(QueryTree)
    BIND(GetWindowProperty)
    BIND(ChangeProperty)
    BIND(TranslateCoordinates)
    BIND(MoveResizeWindow)
    BIND(Flush)
    BIND(Free)
#undef BIND
    x.loaded = 1;
    return 1;
}

// A display only where X11 runs: Unity's own Wayland backend has no X11
// window to ask.
static Display* Open(void) {
    const char* name = getenv("DISPLAY");
    return name != NULL && name[0] != '\0' && LoadX11() ? x.OpenDisplay(NULL) : NULL;
}

// The first 32-bit item of a property, which Xlib hands back as a long.
static int ReadLong(Display* display, XWindow window, Atom property, long* value) {
    Atom type;
    int format;
    unsigned long items, after;
    unsigned char* data = NULL;
    if (x.GetWindowProperty(display, window, property, 0, 1, 0, 0, &type, &format, &items, &after, &data) != 0)
        return 0;
    int found = format == 32 && items != 0;
    if (found) *value = *(long*)data;
    if (data != NULL) x.Free(data);
    return found;
}

// This process's top-level window: its pid, and the marker property where
// it has one.
static XWindow Find(Display* display, XWindow window, Atom marker, Atom pid, long process) {
    long value;
    if (ReadLong(display, window, pid, &value) && value == process && ReadLong(display, window, marker, &value))
        return window;
    XWindow root, parent, *children = NULL;
    unsigned int count = 0;
    if (x.QueryTree(display, window, &root, &parent, &children, &count) == 0) return 0;
    XWindow found = 0;
    for (unsigned int i = 0; i < count && found == 0; i++) found = Find(display, children[i], marker, pid, process);
    if (children != NULL) x.Free(children);
    return found;
}

// The decorations flag of _MOTIF_WM_HINTS on this process's top-level
// window, the hint -popupwindow clears, and with a place, its position and
// size in the same request. Native Wayland has no such hint.
int32_t c3platform_window_frame(const c3platform_frame_request* request, c3platform_frame_result* result) {
    memset(result, 0, sizeof *result);
    Display* display = Open();
    if (display == NULL) return 0;
    Atom hints = x.InternAtom(display, "_MOTIF_WM_HINTS", 0);
    Atom pid = x.InternAtom(display, "_NET_WM_PID", 1);
    XWindow root = x.DefaultRootWindow(display);
    XWindow window = pid == 0 ? 0 : Find(display, root, hints, pid, getpid());
    if (window == 0) {
        x.CloseDisplay(display);
        return 0;
    }
    int left = 0, top = 0;
    XWindow child;
    x.TranslateCoordinates(display, window, root, 0, 0, &left, &top, &child);
    // flags (decorations), functions, decorations, input mode, status
    long framed[5] = {2, 0, 1, 0, 0};
    x.ChangeProperty(display, window, hints, hints, 32, 0, (const unsigned char*)framed, 5);
    result->window = (int64_t)window;
    result->before.x = result->after.x = left;
    result->before.y = result->after.y = top;
    if (request->place) {
        // Unity's position is relative to the window's display.
        int target_x = left - request->unity_x + request->x, target_y = top - request->unity_y + request->y;
        x.MoveResizeWindow(display, window, target_x, target_y, (unsigned)request->width, (unsigned)request->height);
        result->after.x = target_x;
        result->after.y = target_y;
        result->after.width = request->width;
        result->after.height = request->height;
    }
    x.Flush(display);
    x.CloseDisplay(display);
    return 1;
}

int32_t c3platform_window_minimized(void) {
    static int unavailable;
    static Display* display;
    static Atom state, hidden;
    static XWindow window;
    if (unavailable) return -1;
    if (display == NULL) {
        display = Open();
        if (display == NULL) {
            unavailable = 1;
            return -1;
        }
        state = x.InternAtom(display, "_NET_WM_STATE", 0);
        hidden = x.InternAtom(display, "_NET_WM_STATE_HIDDEN", 0);
    }
    if (window == 0) {
        Atom pid = x.InternAtom(display, "_NET_WM_PID", 1);
        if (pid == 0) return -1;
        // The decorations hint marks the top-level window where Unity set
        // it; otherwise the first with this process's id.
        XWindow root = x.DefaultRootWindow(display);
        window = Find(display, root, x.InternAtom(display, "_MOTIF_WM_HINTS", 0), pid, getpid());
        if (window == 0) window = Find(display, root, pid, pid, getpid());
        if (window == 0) return -1;
    }
    Atom type;
    int format;
    unsigned long items, after;
    unsigned char* data = NULL;
    if (x.GetWindowProperty(display, window, state, 0, 64, 0, 0, &type, &format, &items, &after, &data) != 0)
        return -1;
    int minimized = 0;
    if (format == 32)
        for (unsigned long i = 0; i < items && !minimized; i++) minimized = ((Atom*)data)[i] == hidden;
    if (data != NULL) x.Free(data);
    return minimized;
}

int64_t c3platform_resident_bytes(void) {
    FILE* file = fopen("/proc/self/statm", "r");
    if (file == NULL) return 0;
    long long size = 0, resident = 0;
    int read = fscanf(file, "%lld %lld", &size, &resident);
    fclose(file);
    return read == 2 ? resident * sysconf(_SC_PAGESIZE) : 0;
}
