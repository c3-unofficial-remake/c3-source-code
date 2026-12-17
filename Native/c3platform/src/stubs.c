// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

// What a platform has no such thing for: every function exists everywhere
// (c3platform.h), so the managed side binds one library on every platform.
#include "c3platform.h"

#include <string.h>

#if !defined(_WIN32) && !defined(__APPLE__)
int32_t c3platform_window_activate(void) { return 0; }
float c3platform_display_scale(void) { return 0; }
#endif

#if !defined(__APPLE__)
int32_t c3platform_window_center(int32_t width, int32_t height, double* corner_x, double* corner_y, double* scale,
                                 c3platform_frame_result* result) {
    (void)width;
    (void)height;
    *corner_x = *corner_y = *scale = 0;
    memset(result, 0, sizeof *result);
    return 0;
}
uint64_t c3platform_window_presentation(void) { return 0; }
void c3platform_window_set_presentation(uint64_t options) { (void)options; }
int32_t c3platform_window_screen_area(c3platform_screen_area* area) {
    memset(area, 0, sizeof *area);
    return 0;
}
uint32_t c3platform_display_current(int32_t* width, int32_t* height) {
    *width = *height = 0;
    return 0;
}
int32_t c3platform_display_native(uint32_t display, int32_t* width, int32_t* height) {
    (void)display;
    *width = *height = 0;
    return 0;
}
int32_t c3platform_gestures_start(void) { return 0; }
void c3platform_gestures_read(c3platform_gestures* gestures) { memset(gestures, 0, sizeof *gestures); }
void c3platform_gestures_stop(void) {}
void c3platform_haptic(int32_t pattern) { (void)pattern; }
#endif

#if !defined(_WIN32)
c3platform_contacts* c3platform_contacts_open(int32_t* error) {
    *error = 0;
    return NULL;
}
int32_t c3platform_contacts_read(c3platform_contacts* contacts, c3platform_contact_frame* frame,
                                 c3platform_contact* touching, int32_t capacity) {
    (void)contacts;
    (void)touching;
    (void)capacity;
    memset(frame, 0, sizeof *frame);
    return 0;
}
void c3platform_contacts_quit(c3platform_contacts* contacts) { (void)contacts; }
void c3platform_contacts_close(c3platform_contacts* contacts) { (void)contacts; }
int32_t c3platform_wheel_start(void) { return 0; }
int32_t c3platform_wheel_read(c3platform_wheel_event* events, int32_t capacity) {
    (void)events;
    (void)capacity;
    return 0;
}
int32_t c3platform_wheel_stop(void) { return 1; }
void* c3platform_thread_open(void) { return NULL; }
void c3platform_thread_cancel_io(void* thread) { (void)thread; }
void c3platform_thread_close(void* thread) { (void)thread; }
int32_t c3platform_window_grant_foreground(int32_t process) {
    (void)process;
    return 0;
}
int32_t c3platform_console_attach_parent(void) { return 0; }
int32_t c3platform_message(const char* title, const char* text, int32_t error) {
    (void)title;
    (void)text;
    (void)error;
    return 0;
}
int32_t c3platform_pick_folder(char* folder, int32_t capacity) {
    (void)folder;
    (void)capacity;
    return -1;
}
#endif

#if defined(_WIN32)
int32_t c3platform_real_path(const char* path, char* resolved, int32_t capacity) {
    (void)path;
    (void)resolved;
    (void)capacity;
    return -1;
}
int32_t c3platform_input_wait(int32_t descriptor, int32_t milliseconds) {
    (void)descriptor;
    (void)milliseconds;
    return -1;
}
int32_t c3platform_exec(const char* path, char* const* argv, char* const* envp) {
    (void)path;
    (void)argv;
    (void)envp;
    return -1;
}
#endif
