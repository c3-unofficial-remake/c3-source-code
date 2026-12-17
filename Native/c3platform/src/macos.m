#include "c3platform.h"

#include <math.h>
#include <stdbool.h>
#include <string.h>

#import <AppKit/AppKit.h>
#import <CoreGraphics/CoreGraphics.h>
#include <mach/mach.h>

// --- Window ---------------------------------------------------------------

// The NSWindow's frame is in the screen's points with the origin at the
// bottom left. styleMask stays untouched: toggling it between borderless
// and titled drops firstResponder off the player view and breaks
// fullscreen mouse input.

static NSWindow* PlayerWindow(void) {
    NSWindow* window = NSApp.mainWindow;
    if (window == nil) window = NSApp.keyWindow;
    return window != nil ? window : NSApp.windows.firstObject;
}

static c3platform_rect ToRect(NSRect rect) {
    return (c3platform_rect){rect.origin.x, rect.origin.y, rect.size.width, rect.size.height};
}

// activateIgnoringOtherApps: runs on every supported macOS; from macOS 14
// it is a plain activation request, which an app the user just launched
// is granted.
int32_t c3platform_window_activate(void) {
#pragma clang diagnostic push
#pragma clang diagnostic ignored "-Wdeprecated-declarations"
    [NSApp activateIgnoringOtherApps:YES];
#pragma clang diagnostic pop
    NSWindow* window = PlayerWindow();
    [window makeKeyAndOrderFront:nil];
    return window != nil ? 1 : 0;
}

int32_t c3platform_window_center(int32_t width, int32_t height, double* corner_x, double* corner_y, double* scale,
                                 c3platform_frame_result* result) {
    memset(result, 0, sizeof *result);
    *corner_x = *corner_y = *scale = 0;
    NSWindow* window = PlayerWindow();
    if (window == nil) return 0;
    NSRect before = window.frame;
    *corner_x = before.origin.x;
    *corner_y = before.origin.y + before.size.height;
    NSRect screen = window.screen.frame;
    *scale = window.backingScaleFactor;
    NSRect frame = [window frameRectForContentRect:NSMakeRect(0, 0, width / *scale, height / *scale)];
    frame.origin.x = round(screen.origin.x + (screen.size.width - frame.size.width) / 2);
    frame.origin.y = round(screen.origin.y + (screen.size.height - frame.size.height) / 2);
    [window setFrame:frame display:YES animate:NO];
    result->before = ToRect(before);
    result->after = ToRect(window.frame);
    return 1;
}

// The content at the size and the top-left at the corner inside the
// screen's visible frame (below the menu bar, beside the Dock), in one
// animated change.
int32_t c3platform_window_frame(const c3platform_frame_request* request, c3platform_frame_result* result) {
    memset(result, 0, sizeof *result);
    NSWindow* window = PlayerWindow();
    if (!request->place || window == nil) return 0;
    NSRect before = window.frame;
    double scale = window.backingScaleFactor;
    NSRect frame = [window frameRectForContentRect:NSMakeRect(0, 0, request->width / scale, request->height / scale)];
    NSRect visible = window.screen.visibleFrame;
    frame.size.width = fmin(frame.size.width, visible.size.width);
    frame.size.height = fmin(frame.size.height, visible.size.height);
    frame.origin.x = fmax(visible.origin.x,
        fmin(request->corner_x, visible.origin.x + visible.size.width - frame.size.width));
    frame.origin.y = fmax(visible.origin.y,
        fmin(request->corner_y - frame.size.height, visible.origin.y + visible.size.height - frame.size.height));
    [window setFrame:frame display:YES animate:YES];
    [window makeKeyAndOrderFront:nil];
    result->before = ToRect(before);
    result->after = ToRect(frame);
    return 1;
}

int32_t c3platform_window_minimized(void) {
    NSWindow* window = PlayerWindow();
    return window == nil ? -1 : window.isMiniaturized ? 1 : 0;
}

uint64_t c3platform_window_presentation(void) {
    return (uint64_t)NSApp.presentationOptions;
}

void c3platform_window_set_presentation(uint64_t options) {
    // AppKit raises on a combination it refuses; that must not cross into
    // the caller.
    @try {
        NSApp.presentationOptions = (NSApplicationPresentationOptions)options;
    } @catch (NSException* exception) {
        NSLog(@"c3platform: presentation options 0x%llx refused: %@", options, exception.reason);
    }
}

int32_t c3platform_window_screen_area(c3platform_screen_area* area) {
    memset(area, 0, sizeof *area);
    NSWindow* window = PlayerWindow();
    NSScreen* screen = window.screen;
    if (screen == nil) return 0;
    area->content = ToRect([window convertRectToScreen:window.contentLayoutRect]);
    area->screen = ToRect(screen.frame);
    area->safe_top = screen.safeAreaInsets.top;
    NSPoint pointer = NSEvent.mouseLocation;
    area->pointer_x = pointer.x;
    area->pointer_y = pointer.y;
    return 1;
}

// --- Display --------------------------------------------------------------

float c3platform_display_scale(void) {
    NSScreen* screen = NSApp.mainWindow.screen;
    if (screen == nil) screen = NSScreen.mainScreen;
    return screen == nil ? 1 : (float)screen.backingScaleFactor;
}

uint32_t c3platform_display_current(int32_t* width, int32_t* height) {
    *width = *height = 0;
    NSWindow* window = NSApp.mainWindow;
    if (window == nil) window = NSApp.windows.firstObject;
    NSScreen* screen = window.screen;
    if (screen == nil) screen = NSScreen.mainScreen;
    NSNumber* number = screen.deviceDescription[@"NSScreenNumber"];
    if (number == nil) return 0;
    CGDirectDisplayID display = number.unsignedIntValue;
    CGDisplayModeRef mode = CGDisplayCopyDisplayMode(display);
    if (mode == NULL) return 0;
    *width = (int32_t)CGDisplayModeGetPixelWidth(mode);
    *height = (int32_t)CGDisplayModeGetPixelHeight(mode);
    CGDisplayModeRelease(mode);
    return display;
}

// The widest mode IOKit marks native (kDisplayModeNativeFlag).
int32_t c3platform_display_native(uint32_t display, int32_t* width, int32_t* height) {
    *width = *height = 0;
    CFArrayRef modes = CGDisplayCopyAllDisplayModes(display, NULL);
    if (modes == NULL) return 0;
    for (CFIndex index = 0; index < CFArrayGetCount(modes); index++) {
        CGDisplayModeRef mode = (CGDisplayModeRef)CFArrayGetValueAtIndex(modes, index);
        if ((CGDisplayModeGetIOFlags(mode) & 0x02000000) == 0) continue;
        int32_t mode_width = (int32_t)CGDisplayModeGetPixelWidth(mode);
        if (mode_width > *width) {
            *width = mode_width;
            *height = (int32_t)CGDisplayModeGetPixelHeight(mode);
        }
    }
    CFRelease(modes);
    return 1;
}

// --- Process --------------------------------------------------------------

int64_t c3platform_resident_bytes(void) {
    struct mach_task_basic_info info;
    mach_msg_type_number_t count = MACH_TASK_BASIC_INFO_COUNT;
    return task_info(mach_task_self(), MACH_TASK_BASIC_INFO, (task_info_t)&info, &count) == KERN_SUCCESS
        ? (int64_t)info.resident_size : 0;
}

// --- Trackpad gestures ----------------------------------------------------

// The gestures Unity's Input System does not report: pinch, two-finger
// rotate, an Option-held two-finger orbit, smart zoom (a two-finger double
// tap), force click, and whether a scroll came from a trackpad rather than
// a wheel or a Magic Mouse. An AppKit local monitor watches the
// application's own events and passes every event on unchanged. To see the
// fingers, it lets the windows' content views take indirect touches.

// AppKit delivers events and the monitor's handler on the main thread,
// where Unity reads too, so the totals need no lock.
static id monitor;
static c3platform_gestures pending;
static double magnification = 1;
// A rotation starts only past this many degrees, so the small turn every
// pinch and two-finger move carries does not tilt the view.
static const double RotationDeadZone = 4;
static double rotationGesture;
static bool rotating;
static NSInteger pressureStage;
static double lastForceClick;
// Fingers on the trackpad, from its gesture events. A two-finger trackpad
// scroll has two; a Magic Mouse scrolls under one. Until a gesture event
// arrives the source is unknown and phased precise scroll counts as touch.
static NSUInteger touching;
static bool touchesKnown;
// Decided as a phased scroll begins and kept through its momentum.
static bool scrollIsTouch;
static bool scrollOrbits;

// Gesture events carry touches only to views that take indirect touches.
static void AllowTouches(NSWindow* window) {
    NSView* view = window.contentView;
    if (view != nil && !(view.allowedTouchTypes & NSTouchTypeMaskIndirect))
        view.allowedTouchTypes |= NSTouchTypeMaskIndirect;
}

int32_t c3platform_gestures_start(void) {
    if (monitor != nil) return 1;
    if (![NSThread isMainThread]) return 0;
    for (NSWindow* window in NSApp.windows) AllowTouches(window);
    NSEventMask mask = NSEventMaskScrollWheel | NSEventMaskMagnify | NSEventMaskRotate |
        NSEventMaskSmartMagnify | NSEventMaskPressure | NSEventMaskGesture;
    monitor = [NSEvent addLocalMonitorForEventsMatchingMask:mask handler:^NSEvent*(NSEvent* event) {
        switch (event.type) {
            case NSEventTypeGesture:
                touching = [event touchesMatchingPhase:NSTouchPhaseTouching inView:nil].count;
                touchesKnown = true;
                break;
            case NSEventTypeScrollWheel: {
                if (event.window != nil) AllowTouches(event.window);
                CGFloat scale = event.window != nil ? event.window.backingScaleFactor : 1;
                // Smoothing utilities post precise wheel deltas without a
                // phase; only touch scrolling has one.
                bool phased = event.phase != NSEventPhaseNone || event.momentumPhase != NSEventPhaseNone;
                if (event.phase & (NSEventPhaseBegan | NSEventPhaseMayBegin)) {
                    scrollIsTouch = !touchesKnown || touching >= 2;
                    scrollOrbits = (event.modifierFlags & NSEventModifierFlagOption) != 0;
                }
                bool touch = event.hasPreciseScrollingDeltas && phased && scrollIsTouch;
                if (touch && scrollOrbits) {
                    // Natural scrolling moves the content with the fingers;
                    // the other setting moves it against them.
                    float direction = event.isDirectionInvertedFromDevice ? 1 : -1;
                    pending.orbit_x += (float)(event.scrollingDeltaX * scale) * direction;
                    pending.orbit_y -= (float)(event.scrollingDeltaY * scale) * direction;
                    pending.orbit_events++;
                } else if (touch) {
                    pending.precise_scroll_x += (float)(event.scrollingDeltaX * scale);
                    pending.precise_scroll_y += (float)(event.scrollingDeltaY * scale);
                    pending.precise_scroll_events++;
                } else {
                    // Lines, as Unity reports them.
                    pending.wheel_scroll_x += (float)(event.hasPreciseScrollingDeltas ? event.deltaX : event.scrollingDeltaX);
                    pending.wheel_scroll_y += (float)(event.hasPreciseScrollingDeltas ? event.deltaY : event.scrollingDeltaY);
                    pending.wheel_scroll_events++;
                }
                break;
            }
            case NSEventTypeMagnify:
                magnification *= 1 + event.magnification;
                break;
            case NSEventTypeRotate: {
                if (event.phase & (NSEventPhaseBegan | NSEventPhaseMayBegin)) {
                    rotationGesture = 0;
                    rotating = false;
                }
                double before = rotationGesture;
                rotationGesture += event.rotation;
                if (!rotating && fabs(rotationGesture) > RotationDeadZone) {
                    rotating = true;
                    // Only the part past the dead zone turns.
                    before = copysign(RotationDeadZone, rotationGesture);
                }
                if (rotating) pending.rotation += (float)(rotationGesture - before);
                if (rotating && (event.phase & (NSEventPhaseEnded | NSEventPhaseCancelled))) {
                    pending.rotation_ends++;
                    rotating = false;
                }
                break;
            }
            case NSEventTypeSmartMagnify:
                pending.smart_zooms++;
                break;
            case NSEventTypePressure:
                if (event.stage == 2 && pressureStage < 2) {
                    pending.force_clicks++;
                    lastForceClick = NSProcessInfo.processInfo.systemUptime;
                }
                pressureStage = event.stage;
                break;
            default:
                break;
        }
        return event;
    }];
    return monitor != nil ? 1 : 0;
}

void c3platform_gestures_read(c3platform_gestures* gestures) {
    pending.magnification = (float)(magnification - 1);
    pending.force_click_age = pending.force_clicks > 0
        ? (float)(NSProcessInfo.processInfo.systemUptime - lastForceClick) : -1;
    *gestures = pending;
    pending = (c3platform_gestures){0};
    magnification = 1;
}

void c3platform_haptic(int32_t pattern) {
    [NSHapticFeedbackManager.defaultPerformer performFeedbackPattern:(NSHapticFeedbackPattern)pattern
                                                     performanceTime:NSHapticFeedbackPerformanceTimeNow];
}

void c3platform_gestures_stop(void) {
    if (monitor == nil) return;
    [NSEvent removeMonitor:monitor];
    monitor = nil;
    pending = (c3platform_gestures){0};
    magnification = 1;
}
