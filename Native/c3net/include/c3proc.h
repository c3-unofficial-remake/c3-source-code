// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

// Child processes through POSIX descriptors and Windows handles, behind
// one C ABI for every player, server, editor and scripting backend.
#ifndef C3PROC_H
#define C3PROC_H

#include <stdint.h>

#if defined(_WIN32)
#define C3PROC_API __declspec(dllexport)
#else
#define C3PROC_API __attribute__((visibility("default")))
#endif

#ifdef __cplusplus
extern "C" {
#endif

// Starts argv[0], searched on PATH, with argv (null-terminated, UTF-8), this
// process's environment plus envp (null-terminated NAME=VALUE, or null), in
// cwd unless it is null. With redirect, the child's stdin, stdout and stderr
// are nonblocking pipes for c3proc_read and c3proc_write; without, they are
// discarded. With control, stream 3 reads a separate child output pipe.
// Windows takes no envp. c3proc_destroy never waits for the child.
// Returns the process, or null with *error set.
C3PROC_API void* c3proc_start(const char* const* argv, const char* const* envp, const char* cwd, int32_t redirect,
    int32_t control, int32_t* error);

#if defined(_WIN32)
// Windows: starts a program shown, with command_line (UTF-8) passed as it is,
// and lets it go. c3proc_start starts every child hidden and quotes each
// argument, which Explorer's "/select," does not take. Returns 0, or -GetLastError().
C3PROC_API int32_t c3proc_open(const char* program, const char* command_line);
#endif

// Streams: 0 stdin (write), 1 stdout, 2 stderr, 3 control output (read).
// Reads return a byte count, would_block, or broken_pipe at EOF. Wait returns
// the exit code (128 + signal on POSIX), or timed_out while still running.
// Calls return negative platform errors on failure. Close is idempotent.
C3PROC_API int32_t c3proc_pid(void* process);
C3PROC_API int32_t c3proc_read(void* process, int32_t stream, uint8_t* buffer, int32_t size);
C3PROC_API int32_t c3proc_write(void* process, const uint8_t* buffer, int32_t size);
C3PROC_API int32_t c3proc_close(void* process, int32_t stream);
C3PROC_API int32_t c3proc_wait(void* process, int32_t timeout_ms);
C3PROC_API int32_t c3proc_kill(void* process);
C3PROC_API void c3proc_destroy(void* process);
C3PROC_API const char* c3proc_strerror(int32_t error);

// The child's inherited control write handle (fd 3 on POSIX), or -1.
// This number belongs to the child: the parent must not write or close it.
C3PROC_API int64_t c3proc_control_handle(void* process);

// Child side: writes every byte, blocking for room, or a negative error.
C3PROC_API int32_t c3proc_write_fd(int64_t handle, const uint8_t* buffer, int32_t size);
C3PROC_API void c3proc_close_fd(int64_t handle);

// Writes all size bytes to the child's stdin, blocking while its pipe is
// full rather than returning would-block: a large write, such as a video
// frame, refills the pipe many times. POSIX waits at most timeout_ms (-1:
// no limit) for room each time; Windows blocks until the child reads or its
// end closes. Returns the bytes written, or a negative error: timed_out when
// none could be written in time.
C3PROC_API int32_t c3proc_write_all(void* process, const uint8_t* buffer, int32_t size, int32_t timeout_ms);

// Platform error constants for nonblocking I/O and waits.
C3PROC_API void c3proc_errors(int32_t* would_block, int32_t* broken_pipe, int32_t* timed_out);

// Called by a child at startup. POSIX: it leads its own process group, so
// c3proc_kill_group reaches what it starts and a signal to its parent's
// group does not, and a write to a pipe nobody reads fails instead of
// killing it. Nothing on Windows.
C3PROC_API void c3proc_bind_to_parent(void);

// POSIX: kills the process group that pid leads. Nothing on Windows.
C3PROC_API void c3proc_kill_group(int32_t pid);

#ifdef __cplusplus
}
#endif

#endif
