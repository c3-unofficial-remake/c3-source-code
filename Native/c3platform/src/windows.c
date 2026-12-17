// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

#include "c3platform.h"

#define COBJMACROS
#include <windows.h>
#include <hidsdi.h>
#include <psapi.h>
#include <shobjidl.h>

#include <math.h>
#include <stdlib.h>
#include <string.h>

// UTF-8 in, UTF-16 for the system; NULL when it does not convert. Free it.
static wchar_t* Wide(const char* text) {
    int length = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, text, -1, NULL, 0);
    if (length <= 0) return NULL;
    wchar_t* wide = malloc(sizeof(wchar_t) * (size_t)length);
    if (wide != NULL && MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, text, -1, wide, length) != length) {
        free(wide);
        return NULL;
    }
    return wide;
}

// UTF-16 to UTF-8 with its terminator: the length without it, or -1 where
// it does not fit.
static int32_t Narrow(const wchar_t* wide, char* text, int32_t capacity) {
    int length = capacity > 0 ? WideCharToMultiByte(CP_UTF8, 0, wide, -1, text, capacity, NULL, NULL) : 0;
    return length > 0 ? length - 1 : -1;
}

// --- Window ---------------------------------------------------------------

// Unity's window on this process, found by its class without an
// enumeration callback.
static HWND UnityWindow(void) {
    DWORD process = GetCurrentProcessId();
    HWND window = NULL;
    while ((window = FindWindowExW(NULL, window, L"UnityWndClass", NULL)) != NULL) {
        DWORD owner = 0;
        GetWindowThreadProcessId(window, &owner);
        if (owner == process) return window;
    }
    return NULL;
}

static void ToRect(const RECT* from, c3platform_rect* to) {
    to->x = from->left;
    to->y = from->top;
    to->width = from->right - from->left;
    to->height = from->bottom - from->top;
}

int32_t c3platform_window_activate(void) {
    HWND window = UnityWindow();
    return window != NULL && SetForegroundWindow(window) ? 1 : 0;
}

int32_t c3platform_window_grant_foreground(int32_t process) {
    return AllowSetForegroundWindow((DWORD)process) ? 1 : 0;
}

// --- Console --------------------------------------------------------------

// A pipe or a file: a console handle this process holds without a console
// of its own does not answer.
static int Redirected(DWORD which) {
    HANDLE handle = GetStdHandle(which);
    return handle != NULL && handle != INVALID_HANDLE_VALUE && GetFileType(handle) != FILE_TYPE_UNKNOWN;
}

int32_t c3platform_console_attach_parent(void) {
    int output = Redirected(STD_OUTPUT_HANDLE), error = Redirected(STD_ERROR_HANDLE);
    if (output && error) return 0;
    if (!AttachConsole(ATTACH_PARENT_PROCESS)) return 0;
    HANDLE console = CreateFileW(L"CONOUT$", GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, NULL,
                                 OPEN_EXISTING, 0, NULL);
    if (console == INVALID_HANDLE_VALUE) return 0;
    if (!output) SetStdHandle(STD_OUTPUT_HANDLE, console);
    if (!error) SetStdHandle(STD_ERROR_HANDLE, console);
    return 1;
}

// ExitProcess would still run every library's detach, the engine's too.
void c3platform_process_exit(int32_t code) { TerminateProcess(GetCurrentProcess(), (UINT)code); }

// Unity keeps -popupwindow for the session and drops the frame again on
// every windowed resize, so the frame goes back around the client at its
// size, wherever it is.
static int32_t Frame(HWND window, DWORD style, int x, int y, int width, int height,
                     c3platform_frame_result* result) {
    DWORD framed = (style & ~WS_POPUP) | WS_OVERLAPPEDWINDOW;
    RECT before, after;
    GetWindowRect(window, &before);
    SetWindowLongPtrW(window, GWL_STYLE, (LONG_PTR)framed);
    RECT bounds = {0, 0, width, height};
    AdjustWindowRectExForDpi(&bounds, framed, FALSE, (DWORD)GetWindowLongPtrW(window, GWL_EXSTYLE),
                             GetDpiForWindow(window));
    BOOL placed = SetWindowPos(window, NULL, x, y, bounds.right - bounds.left, bounds.bottom - bounds.top,
                               SWP_FRAMECHANGED | SWP_NOZORDER | SWP_NOACTIVATE);
    GetWindowRect(window, &after);
    result->window = (int64_t)(intptr_t)window;
    result->style_before = style;
    result->style_after = framed;
    ToRect(&before, &result->before);
    ToRect(&after, &result->after);
    return placed ? 1 : 0;
}

int32_t c3platform_window_frame(const c3platform_frame_request* request, c3platform_frame_result* result) {
    memset(result, 0, sizeof *result);
    HWND window = UnityWindow();
    if (window == NULL) return 0;
    DWORD style = (DWORD)GetWindowLongPtrW(window, GWL_STYLE);
    if (request->place) {
        // Unity's position is the window's corner relative to its display.
        RECT now;
        GetWindowRect(window, &now);
        return Frame(window, style, now.left - request->unity_x + request->x, now.top - request->unity_y + request->y,
                     request->width, request->height, result);
    }
    if ((style & WS_POPUP) == 0) return 1;
    RECT client;
    GetClientRect(window, &client);
    // A fullscreen window Unity has not reported yet.
    if (client.right >= request->display_width && client.bottom >= request->display_height) return 1;
    // The window keeps its corner where Unity put it, so a window at the
    // display's edge keeps its title bar on the display.
    POINT origin = {0, 0};
    ClientToScreen(window, &origin);
    return Frame(window, style, origin.x, origin.y, client.right, client.bottom, result);
}

int32_t c3platform_window_minimized(void) {
    static HWND window;
    if (window == NULL || !IsWindow(window)) window = UnityWindow();
    return window == NULL ? -1 : IsIconic(window) ? 1 : 0;
}

// --- Display --------------------------------------------------------------

// Without a window, the system's scale as a per-monitor aware process reads
// it: an unaware one, such as the launcher, reads 96. Only this thread
// turns aware, and only for the read.
float c3platform_display_scale(void) {
    HWND window = GetActiveWindow();
    if (window != NULL) return GetDpiForWindow(window) / 96.0f;
    DPI_AWARENESS_CONTEXT previous = SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    UINT dpi = GetDpiForSystem();
    if (previous != NULL) SetThreadDpiAwarenessContext(previous);
    return dpi / 96.0f;
}

// --- Touchpad contacts ----------------------------------------------------

#define PAGE_GENERIC 0x01
#define PAGE_BUTTON 0x09
#define PAGE_DIGITIZER 0x0D
#define USAGE_TOUCHPAD 0x05
#define USAGE_X 0x30
#define USAGE_Y 0x31
#define USAGE_TIP_SWITCH 0x42
#define USAGE_CONFIDENCE 0x47
#define USAGE_CONTACT_ID 0x51
#define USAGE_CONTACT_COUNT 0x54
#define USAGE_CAPACITY 64

// Millimetres a touchpad without physical units is taken to be wide.
#define ASSUMED_WIDTH 100.0f

typedef enum { FLAG_MISSING, FLAG_BUTTON, FLAG_VALUE } flag_kind;

typedef struct finger {
    USHORT link;
    HIDP_VALUE_CAPS x, y;
    float millimetres_per_x, millimetres_per_y;
    flag_kind tip, confidence;
} finger;

// One touchpad's finger collections, from its HID report descriptor, and
// the frame its reports are building.
typedef struct touchpad {
    HANDLE device;
    // NULL for a touch pad collection with no fingers: not a precision touchpad.
    PHIDP_PREPARSED_DATA preparsed;
    UCHAR report_id;
    finger* fingers;
    int finger_count;
    int has_count;
    USHORT count_link;
    USAGE usages[USAGE_CAPACITY];
    c3platform_contact* frame;
    int frame_count, frame_capacity;
    int expected;
    int frame_pressed;
    c3platform_contact* touching;
    int touching_count;
    int pressed;
} touchpad;

struct c3platform_contacts {
    HWND window;
    DWORD thread;
    touchpad* touchpads;
    int touchpad_count;
    BYTE* buffer;
    UINT buffer_size;
    // The input message being read, its reports and the next one to feed.
    MSG message;
    int has_message;
    touchpad* reading;
    const BYTE* reports;
    DWORD report_size, report_count, report_index;
    int in_front;
};

static int Has(const HIDP_VALUE_CAPS* caps, USAGE page, USAGE usage) {
    return caps->UsagePage == page &&
        (caps->IsRange ? usage >= caps->Range.UsageMin && usage <= caps->Range.UsageMax : usage == caps->NotRange.Usage);
}

static const HIDP_VALUE_CAPS* Find(const HIDP_VALUE_CAPS* values, USHORT count, USHORT link, USAGE page, USAGE usage) {
    for (USHORT i = 0; i < count; i++)
        if (values[i].LinkCollection == link && Has(&values[i], page, usage)) return &values[i];
    return NULL;
}

static int LogicalRange(const HIDP_VALUE_CAPS* caps) {
    int range = caps->LogicalMax - caps->LogicalMin;
    return range > 1 ? range : 1;
}

// HID's centimetre or inch units with a signed exponent; a zero physical
// range means physical equals logical. 0 without units.
static float MillimetresPerUnit(const HIDP_VALUE_CAPS* caps) {
    float unit = caps->Units == 0x11 ? 10.0f : caps->Units == 0x13 ? 25.4f : 0.0f;
    if (unit == 0.0f) return 0.0f;
    int exponent = (int)(caps->UnitsExp & 0xF);
    if (exponent >= 8) exponent -= 16;
    int physical = caps->PhysicalMax == caps->PhysicalMin ? LogicalRange(caps) : caps->PhysicalMax - caps->PhysicalMin;
    return physical * unit * powf(10.0f, (float)exponent) / LogicalRange(caps);
}

static int Decode(const HIDP_VALUE_CAPS* caps, int raw) {
    if (caps->LogicalMin >= 0 || caps->BitSize <= 0 || caps->BitSize >= 32) return raw;
    int shift = 32 - caps->BitSize;
    return (int)((unsigned)raw << shift) >> shift;
}

static flag_kind Kind(const HIDP_VALUE_CAPS* values, USHORT count, PHIDP_PREPARSED_DATA preparsed, USHORT link,
                      USAGE usage) {
    if (Find(values, count, link, PAGE_DIGITIZER, usage) != NULL) return FLAG_VALUE;
    HIDP_BUTTON_CAPS buttons[1];
    USHORT length = 1;
    return HidP_GetSpecificButtonCaps(HidP_Input, PAGE_DIGITIZER, link, usage, buttons, &length, preparsed) ==
                   HIDP_STATUS_SUCCESS && length > 0
        ? FLAG_BUTTON
        : FLAG_MISSING;
}

static void OpenTouchpad(touchpad* pad) {
    UINT size = 0;
    GetRawInputDeviceInfoW(pad->device, RIDI_PREPARSEDDATA, NULL, &size);
    if (size == 0) return;
    PHIDP_PREPARSED_DATA preparsed = (PHIDP_PREPARSED_DATA)malloc(size);
    HIDP_CAPS caps;
    HIDP_VALUE_CAPS* values = NULL;
    if (preparsed == NULL || GetRawInputDeviceInfoW(pad->device, RIDI_PREPARSEDDATA, preparsed, &size) == (UINT)-1 ||
        HidP_GetCaps(preparsed, &caps) != HIDP_STATUS_SUCCESS)
        goto fail;
    USHORT count = caps.NumberInputValueCaps;
    values = (HIDP_VALUE_CAPS*)calloc(count ? count : 1, sizeof *values);
    if (count == 0 || values == NULL || HidP_GetValueCaps(HidP_Input, values, &count, preparsed) != HIDP_STATUS_SUCCESS)
        goto fail;

    pad->fingers = (finger*)calloc(count, sizeof *pad->fingers);
    if (pad->fingers == NULL) goto fail;
    for (USHORT i = 0; i < count; i++) {
        const HIDP_VALUE_CAPS* id = &values[i];
        if (Has(id, PAGE_DIGITIZER, USAGE_CONTACT_COUNT)) {
            pad->has_count = 1;
            pad->count_link = id->LinkCollection;
        }
        if (!Has(id, PAGE_DIGITIZER, USAGE_CONTACT_ID)) continue;
        const HIDP_VALUE_CAPS* x = Find(values, count, id->LinkCollection, PAGE_GENERIC, USAGE_X);
        const HIDP_VALUE_CAPS* y = Find(values, count, id->LinkCollection, PAGE_GENERIC, USAGE_Y);
        if (x == NULL || y == NULL) continue;
        if (pad->finger_count == 0) pad->report_id = x->ReportID;
        finger* f = &pad->fingers[pad->finger_count++];
        f->link = id->LinkCollection;
        f->x = *x;
        f->y = *y;
        f->millimetres_per_x = MillimetresPerUnit(x);
        if (f->millimetres_per_x == 0.0f) f->millimetres_per_x = ASSUMED_WIDTH / LogicalRange(x);
        f->millimetres_per_y = MillimetresPerUnit(y);
        if (f->millimetres_per_y == 0.0f) f->millimetres_per_y = f->millimetres_per_x;
        f->tip = Kind(values, count, preparsed, id->LinkCollection, USAGE_TIP_SWITCH);
        f->confidence = Kind(values, count, preparsed, id->LinkCollection, USAGE_CONFIDENCE);
    }
    if (pad->finger_count == 0) goto fail;
    free(values);
    pad->preparsed = preparsed;
    return;

fail:
    free(values);
    free(preparsed);
    free(pad->fingers);
    pad->fingers = NULL;
    pad->finger_count = 0;
}

static void CloseTouchpad(touchpad* pad) {
    free(pad->preparsed);
    free(pad->fingers);
    free(pad->frame);
    free(pad->touching);
}

// 1 with the value; 0 when the report lacks it.
static int Value(const touchpad* pad, const BYTE* report, DWORD length, USAGE page, USHORT link, USAGE usage,
                 int* value) {
    ULONG raw = 0;
    if (HidP_GetUsageValue(HidP_Input, page, link, usage, &raw, pad->preparsed, (PCHAR)report, length) !=
        HIDP_STATUS_SUCCESS)
        return 0;
    *value = (int)raw;
    return 1;
}

static int Usages(touchpad* pad, const BYTE* report, DWORD length, USAGE page, USHORT link, ULONG* count) {
    *count = USAGE_CAPACITY;
    return HidP_GetUsages(HidP_Input, page, link, pad->usages, count, pad->preparsed, (PCHAR)report, length) ==
        HIDP_STATUS_SUCCESS;
}

static int Contains(const USAGE* usages, ULONG count, USAGE usage) {
    for (ULONG i = 0; i < count; i++)
        if (usages[i] == usage) return 1;
    return 0;
}

// The first button, in whichever collection holds it.
static int ButtonDown(touchpad* pad, const BYTE* report, DWORD length) {
    ULONG count;
    return Usages(pad, report, length, PAGE_BUTTON, 0, &count) && Contains(pad->usages, count, 1);
}

// A tip switch or confidence flag, usually a button: 1 or 0, or -1 when
// the touchpad has none or the report lacks it.
static int Flag(touchpad* pad, const BYTE* report, DWORD length, USHORT link, USAGE usage, flag_kind kind) {
    if (kind == FLAG_MISSING) return -1;
    if (kind == FLAG_VALUE) {
        int value;
        return Value(pad, report, length, PAGE_DIGITIZER, link, usage, &value) ? value != 0 : -1;
    }
    ULONG count;
    if (!Usages(pad, report, length, PAGE_DIGITIZER, link, &count)) return -1;
    return Contains(pad->usages, count, usage);
}

// Adds one report; 1 once a frame is whole. A touchpad in hybrid mode
// spreads a frame over several reports: the first carries the frame's
// contact count, the rest zero.
static int Feed(touchpad* pad, const BYTE* report, DWORD length) {
    if (length == 0 || (pad->report_id != 0 && report[0] != pad->report_id)) return 0;

    int count = 0;
    int has_count = pad->has_count && Value(pad, report, length, PAGE_DIGITIZER, pad->count_link, USAGE_CONTACT_COUNT, &count);
    if (!has_count || count > 0 || pad->expected == 0) {
        pad->frame_count = 0;
        pad->expected = has_count ? count : pad->finger_count;
        pad->frame_pressed = 0;
    }
    pad->frame_pressed |= ButtonDown(pad, report, length);

    int take = pad->expected - pad->frame_count;
    if (take < 0) take = 0;
    if (take > pad->finger_count) take = pad->finger_count;
    if (pad->frame_count + take > pad->frame_capacity) {
        int capacity = pad->frame_count + take;
        c3platform_contact* grown = (c3platform_contact*)realloc(pad->frame, capacity * sizeof *grown);
        if (grown == NULL) return 0;
        pad->frame = grown;
        grown = (c3platform_contact*)realloc(pad->touching, capacity * sizeof *grown);
        if (grown == NULL) return 0;
        pad->touching = grown;
        pad->frame_capacity = capacity;
    }
    for (int i = 0; i < take; i++) {
        const finger* f = &pad->fingers[i];
        // Without a contact count only the tip tells a used slot.
        int tip = Flag(pad, report, length, f->link, USAGE_TIP_SWITCH, f->tip);
        if (tip < 0) tip = has_count;
        int confident = Flag(pad, report, length, f->link, USAGE_CONFIDENCE, f->confidence);
        if (confident < 0) confident = 1;
        int id = -1, x = 0, y = 0;
        int has_id = Value(pad, report, length, PAGE_DIGITIZER, f->link, USAGE_CONTACT_ID, &id);
        int has_x = Value(pad, report, length, PAGE_GENERIC, f->link, USAGE_X, &x);
        int has_y = Value(pad, report, length, PAGE_GENERIC, f->link, USAGE_Y, &y);
        if (!has_count && !tip) continue;
        c3platform_contact* contact = &pad->frame[pad->frame_count++];
        contact->id = tip && confident && has_x && has_y ? (has_id ? id : -1) : -1;
        contact->x = (float)(Decode(&f->x, x) - f->x.LogicalMin) * f->millimetres_per_x;
        contact->y = (float)(Decode(&f->y, y) - f->y.LogicalMin) * f->millimetres_per_y;
    }

    if (has_count && pad->frame_count < pad->expected) return 0;

    pad->touching_count = 0;
    for (int i = 0; i < pad->frame_count; i++)
        if (pad->frame[i].id >= 0) pad->touching[pad->touching_count++] = pad->frame[i];
    pad->pressed = pad->frame_pressed;
    pad->frame_count = 0;
    pad->expected = 0;
    return 1;
}

static touchpad* TouchpadOf(c3platform_contacts* contacts, HANDLE device) {
    for (int i = 0; i < contacts->touchpad_count; i++)
        if (contacts->touchpads[i].device == device)
            return contacts->touchpads[i].finger_count > 0 ? &contacts->touchpads[i] : NULL;
    touchpad* grown = (touchpad*)realloc(contacts->touchpads, (contacts->touchpad_count + 1) * sizeof *grown);
    if (grown == NULL) return NULL;
    contacts->touchpads = grown;
    touchpad* pad = &grown[contacts->touchpad_count++];
    memset(pad, 0, sizeof *pad);
    pad->device = device;
    OpenTouchpad(pad);
    return pad->finger_count > 0 ? pad : NULL;
}

static int InFront(void) {
    DWORD process = 0;
    GetWindowThreadProcessId(GetForegroundWindow(), &process);
    return process == GetCurrentProcessId();
}

// Takes an input message's reports to feed one by one.
static void Take(c3platform_contacts* contacts, HRAWINPUT input) {
    contacts->report_count = contacts->report_index = 0;
    UINT size = 0;
    GetRawInputData(input, RID_INPUT, NULL, &size, sizeof(RAWINPUTHEADER));
    if (size > contacts->buffer_size) {
        BYTE* grown = (BYTE*)realloc(contacts->buffer, size);
        if (grown == NULL) return;
        contacts->buffer = grown;
        contacts->buffer_size = size;
    }
    if (size == 0 || GetRawInputData(input, RID_INPUT, contacts->buffer, &size, sizeof(RAWINPUTHEADER)) == (UINT)-1)
        return;
    const RAWINPUT* raw = (const RAWINPUT*)contacts->buffer;
    if (raw->header.dwType != RIM_TYPEHID) return;
    contacts->reading = TouchpadOf(contacts, raw->header.hDevice);
    if (contacts->reading == NULL) return;
    contacts->in_front = InFront();
    contacts->reports = raw->data.hid.bRawData;
    contacts->report_size = raw->data.hid.dwSizeHid;
    contacts->report_count = raw->data.hid.dwCount;
}

c3platform_contacts* c3platform_contacts_open(int32_t* error) {
    *error = 0;
    c3platform_contacts* contacts = (c3platform_contacts*)calloc(1, sizeof *contacts);
    if (contacts == NULL) {
        *error = ERROR_OUTOFMEMORY;
        return NULL;
    }
    contacts->thread = GetCurrentThreadId();
    // A message-only window of a system class, which leaves Raw Input's
    // cleanup to DefWindowProc.
    contacts->window = CreateWindowExW(0, L"STATIC", L"", 0, 0, 0, 0, 0, HWND_MESSAGE, NULL, NULL, NULL);
    RAWINPUTDEVICE device = {PAGE_DIGITIZER, USAGE_TOUCHPAD, RIDEV_INPUTSINK, contacts->window};
    if (contacts->window == NULL || !RegisterRawInputDevices(&device, 1, sizeof device)) {
        *error = (int32_t)GetLastError();
        if (contacts->window != NULL) DestroyWindow(contacts->window);
        free(contacts);
        return NULL;
    }
    return contacts;
}

int32_t c3platform_contacts_read(c3platform_contacts* contacts, c3platform_contact_frame* frame,
                                 c3platform_contact* touching, int32_t capacity) {
    for (;;) {
        while (contacts->report_index < contacts->report_count) {
            const BYTE* report = contacts->reports + (size_t)contacts->report_index * contacts->report_size;
            contacts->report_index++;
            touchpad* pad = contacts->reading;
            if (!Feed(pad, report, contacts->report_size)) continue;
            frame->time = (int32_t)contacts->message.time;
            frame->pressed = contacts->in_front && pad->pressed;
            frame->in_front = contacts->in_front;
            frame->count = 0;
            if (contacts->in_front)
                for (int i = 0; i < pad->touching_count && frame->count < capacity; i++)
                    touching[frame->count++] = pad->touching[i];
            return 1;
        }
        if (contacts->has_message) {
            DispatchMessageW(&contacts->message);
            contacts->has_message = 0;
        }
        if (GetMessageW(&contacts->message, NULL, 0, 0) <= 0) return 0;
        contacts->has_message = 1;
        if (contacts->message.message == WM_INPUT) Take(contacts, (HRAWINPUT)contacts->message.lParam);
    }
}

void c3platform_contacts_quit(c3platform_contacts* contacts) {
    PostThreadMessageW(contacts->thread, WM_QUIT, 0, 0);
}

void c3platform_contacts_close(c3platform_contacts* contacts) {
    RAWINPUTDEVICE device = {PAGE_DIGITIZER, USAGE_TOUCHPAD, RIDEV_REMOVE, NULL};
    RegisterRawInputDevices(&device, 1, sizeof device);
    DestroyWindow(contacts->window);
    for (int i = 0; i < contacts->touchpad_count; i++) CloseTouchpad(&contacts->touchpads[i]);
    free(contacts->touchpads);
    free(contacts->buffer);
    free(contacts);
}

// --- Wheel messages -------------------------------------------------------

#define WHEEL_CAPACITY 256

static SRWLOCK wheel_lock = SRWLOCK_INIT;
static c3platform_wheel_event wheel_events[WHEEL_CAPACITY];
static int wheel_first, wheel_count;
static HWND wheel_window;
static WNDPROC wheel_previous;
// The procedure stays in the window's chain after a stop another
// procedure wrapped; a later start takes its events again rather than
// wrapping it twice.
static int wheel_chained;

static LRESULT CALLBACK WheelProcedure(HWND window, UINT message, WPARAM wParam, LPARAM lParam) {
    if ((message == WM_MOUSEWHEEL || message == WM_MOUSEHWHEEL) && wheel_window != NULL) {
        INPUT_MESSAGE_SOURCE source = {0};
        GetCurrentInputMessageSource(&source);
        c3platform_wheel_event event;
        event.time = (int32_t)GetMessageTime();
        event.delta = GET_WHEEL_DELTA_WPARAM(wParam);
        event.device_type = (int32_t)source.deviceType;
        event.horizontal = message == WM_MOUSEHWHEEL;
        event.control = (GET_KEYSTATE_WPARAM(wParam) & MK_CONTROL) != 0;
        AcquireSRWLockExclusive(&wheel_lock);
        if (wheel_count == WHEEL_CAPACITY) {
            wheel_first = (wheel_first + 1) % WHEEL_CAPACITY;
            wheel_count--;
        }
        wheel_events[(wheel_first + wheel_count++) % WHEEL_CAPACITY] = event;
        ReleaseSRWLockExclusive(&wheel_lock);
    }
    return CallWindowProcW(wheel_previous, window, message, wParam, lParam);
}

int32_t c3platform_wheel_start(void) {
    if (wheel_window != NULL) return 1;
    HWND window = UnityWindow();
    if (window == NULL) return 0;
    if (!wheel_chained) {
        wheel_previous = (WNDPROC)SetWindowLongPtrW(window, GWLP_WNDPROC, (LONG_PTR)WheelProcedure);
        wheel_chained = 1;
    }
    wheel_window = window;
    return 1;
}

int32_t c3platform_wheel_read(c3platform_wheel_event* events, int32_t capacity) {
    AcquireSRWLockExclusive(&wheel_lock);
    int skip = wheel_count > capacity ? wheel_count - capacity : 0;
    int count = wheel_count - skip;
    for (int i = 0; i < count; i++) events[i] = wheel_events[(wheel_first + skip + i) % WHEEL_CAPACITY];
    wheel_first = wheel_count = 0;
    ReleaseSRWLockExclusive(&wheel_lock);
    return count;
}

int32_t c3platform_wheel_stop(void) {
    HWND window = wheel_window;
    wheel_window = NULL;
    AcquireSRWLockExclusive(&wheel_lock);
    wheel_first = wheel_count = 0;
    ReleaseSRWLockExclusive(&wheel_lock);
    if (window == NULL || !wheel_chained) return 1;
    if ((WNDPROC)GetWindowLongPtrW(window, GWLP_WNDPROC) != WheelProcedure) return 0;
    SetWindowLongPtrW(window, GWLP_WNDPROC, (LONG_PTR)wheel_previous);
    wheel_chained = 0;
    return 1;
}

// --- Process --------------------------------------------------------------

int64_t c3platform_resident_bytes(void) {
    PROCESS_MEMORY_COUNTERS counters;
    return GetProcessMemoryInfo(GetCurrentProcess(), &counters, sizeof counters) ? (int64_t)counters.WorkingSetSize : 0;
}

int32_t c3platform_owner_only(const char* path) {
    (void)path;
    return 0;
}

void* c3platform_thread_open(void) {
    // Cancelling another thread's synchronous I/O needs terminate access.
    return OpenThread(THREAD_TERMINATE, FALSE, GetCurrentThreadId());
}

void c3platform_thread_cancel_io(void* thread) {
    if (thread != NULL) CancelSynchronousIo((HANDLE)thread);
}

void c3platform_thread_close(void* thread) {
    if (thread != NULL) CloseHandle((HANDLE)thread);
}

// --- Dialogs --------------------------------------------------------------

int32_t c3platform_message(const char* title, const char* text, int32_t error) {
    wchar_t* wide_title = Wide(title);
    wchar_t* wide_text = Wide(text);
    int shown = wide_title != NULL && wide_text != NULL &&
                MessageBoxW(NULL, wide_text, wide_title, error ? MB_ICONERROR : MB_ICONINFORMATION) != 0;
    free(wide_title);
    free(wide_text);
    return shown ? 1 : 0;
}

int32_t c3platform_pick_folder(char* folder, int32_t capacity) {
    HRESULT initialized = CoInitializeEx(NULL, COINIT_APARTMENTTHREADED | COINIT_DISABLE_OLE1DDE);
    IFileOpenDialog* dialog = NULL;
    IShellItem* item = NULL;
    wchar_t* path = NULL;
    HRESULT result = CoCreateInstance(&CLSID_FileOpenDialog, NULL, CLSCTX_INPROC_SERVER, &IID_IFileOpenDialog,
                                      (void**)&dialog);
    FILEOPENDIALOGOPTIONS options = 0;
    if (SUCCEEDED(result)) result = IFileOpenDialog_GetOptions(dialog, &options);
    if (SUCCEEDED(result)) result = IFileOpenDialog_SetOptions(dialog, options | FOS_PICKFOLDERS | FOS_FORCEFILESYSTEM);
    if (SUCCEEDED(result)) result = IFileOpenDialog_Show(dialog, NULL);
    if (SUCCEEDED(result)) result = IFileOpenDialog_GetResult(dialog, &item);
    if (SUCCEEDED(result)) result = IShellItem_GetDisplayName(item, SIGDN_FILESYSPATH, &path);
    int32_t answer;
    if (result == HRESULT_FROM_WIN32(ERROR_CANCELLED)) {
        answer = 0;
    } else if (FAILED(result)) {
        answer = (int32_t)result;
    } else {
        answer = Narrow(path, folder, capacity);
        if (answer <= 0) answer = (int32_t)HRESULT_FROM_WIN32(ERROR_INSUFFICIENT_BUFFER);
    }
    CoTaskMemFree(path);
    if (item != NULL) IShellItem_Release(item);
    if (dialog != NULL) IFileOpenDialog_Release(dialog);
    if (SUCCEEDED(initialized)) CoUninitialize();
    return answer;
}
