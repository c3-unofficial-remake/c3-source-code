// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

#include "c3platform.h"

#include <errno.h>
#include <limits.h>
#include <poll.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <unistd.h>

int32_t c3platform_owner_only(const char* path) {
    return chmod(path, S_IRUSR | S_IWUSR) == 0 ? 0 : errno;
}

int32_t c3platform_real_path(const char* path, char* resolved, int32_t capacity) {
    char buffer[PATH_MAX];
    if (realpath(path, buffer) == NULL) return -1;
    size_t length = strlen(buffer);
    if (capacity <= 0 || length >= (size_t)capacity) return -1;
    memcpy(resolved, buffer, length + 1);
    return (int32_t)length;
}

// A POSIX read cannot be cancelled from another thread; a reader starts
// one only once this says it returns at once. POLLHUP and POLLERR return
// too, so the read that follows sees the end.
int32_t c3platform_input_wait(int32_t descriptor, int32_t milliseconds) {
    struct pollfd input = {descriptor, POLLIN, 0};
    int ready = poll(&input, 1, milliseconds);
    if (ready < 0) return errno == EINTR ? 0 : -1;
    if (input.revents & POLLNVAL) return -1;
    return ready > 0 ? 1 : 0;
}

void c3platform_process_exit(int32_t code) { _exit(code); }

int32_t c3platform_exec(const char* path, char* const* argv, char* const* envp) {
    execve(path, argv, envp);
    return errno;
}
