// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

#include "c3proc.h"

#include <cerrno>
#include <climits>
#include <cstring>
#include <fcntl.h>
#include <new>
#include <poll.h>
#include <signal.h>
#include <string>
#include <sys/resource.h>
#include <sys/wait.h>
#include <time.h>
#include <unistd.h>
#include <vector>
#if defined(__linux__)
#include <sys/syscall.h>
#endif
#if defined(__APPLE__)
#include <crt_externs.h>
#include <dirent.h>
extern "C" size_t __getdirentries64(int fd, void* buffer, size_t size, off_t* base);
#define environ (*_NSGetEnviron())
#else
extern char** environ;
#endif

namespace
{
    struct Child
    {
        pid_t pid = -1;
        int streams[4] = { -1, -1, -1, -1 };
        bool exited = false;
        int exit_code = 0;
        int64_t control_handle = -1;
    };

    void close_fd(int& fd)
    {
        if (fd >= 0) close(fd);
        fd = -1;
    }

    // Keep every source above the descriptors dup2 replaces, even if the
    // caller closed one of its standard streams before starting a child.
    bool pipe_fds(int (&ends)[2])
    {
#if defined(__linux__)
        if (pipe2(ends, O_CLOEXEC) != 0) return false;
#else
        if (pipe(ends) != 0) return false;
#endif
        for (int& fd : ends)
        {
            if (fd < 4)
            {
                int moved = fcntl(fd, F_DUPFD_CLOEXEC, 4);
                if (moved < 0) return false;
                close(fd);
                fd = moved;
            }
            else if (fcntl(fd, F_SETFD, FD_CLOEXEC) < 0) return false;
        }
        return true;
    }

    void child_error(int fd, int error)
    {
        const char* bytes = reinterpret_cast<const char*>(&error);
        size_t left = sizeof(error);
        while (left > 0)
        {
            ssize_t count = write(fd, bytes, left);
            if (count < 0 && errno == EINTR) continue;
            if (count <= 0) break;
            bytes += count;
            left -= static_cast<size_t>(count);
        }
        _exit(127);
    }

    void close_other_fds(int first, int keep, int max_fd)
    {
#if defined(__linux__) && defined(SYS_close_range)
        if (syscall(SYS_close_range, static_cast<unsigned int>(first), static_cast<unsigned int>(keep - 1), 0) == 0 &&
            syscall(SYS_close_range, static_cast<unsigned int>(keep + 1), UINT_MAX, 0) == 0) return;
#endif
        // Directory syscalls use stack storage: libc directory iterators may
        // allocate or take locks inherited from another thread at fork.
#if defined(__linux__)
        int directory = open("/proc/self/fd", O_RDONLY | O_DIRECTORY | O_CLOEXEC);
        struct Entry
        {
            uint64_t inode;
            int64_t offset;
            unsigned short length;
            unsigned char type;
            char name[1];
        };
#else
        int directory = open("/dev/fd", O_RDONLY | O_DIRECTORY | O_CLOEXEC);
        off_t base = 0;
#endif
        if (directory >= 0)
        {
            alignas(uint64_t) char buffer[8192];
            while (true)
            {
#if defined(__linux__)
                ssize_t count = syscall(SYS_getdents64, directory, buffer, sizeof(buffer));
#else
                ssize_t count = static_cast<ssize_t>(__getdirentries64(directory, buffer, sizeof(buffer), &base));
#endif
                if (count < 0 && errno == EINTR) continue;
                if (count == 0) { close(directory); return; }
                if (count < 0) break;
                for (ssize_t offset = 0; offset < count;)
                {
#if defined(__linux__)
                    auto* entry = reinterpret_cast<Entry*>(buffer + offset);
                    const char* name = entry->name;
                    offset += entry->length;
#else
                    auto* entry = reinterpret_cast<struct dirent*>(buffer + offset);
                    const char* name = entry->d_name;
                    offset += entry->d_reclen;
#endif
                    int fd = 0;
                    if (*name < '0' || *name > '9') continue;
                    for (; *name >= '0' && *name <= '9'; name++) fd = fd * 10 + *name - '0';
                    if (*name == '\0' && fd >= first && fd != keep && fd != directory) close(fd);
                }
            }
            close(directory);
        }
        for (int fd = first; fd < max_fd; fd++) if (fd != keep) close(fd);
    }

    int64_t milliseconds()
    {
        timespec now{};
        clock_gettime(CLOCK_MONOTONIC, &now);
        return static_cast<int64_t>(now.tv_sec) * 1000 + now.tv_nsec / 1000000;
    }
}

void* c3proc_start(const char* const* argv, const char* const* envp, const char* cwd,
    int32_t redirect, int32_t control, int32_t* error)
{
    signal(SIGPIPE, SIG_IGN);
    std::vector<std::string> environment;
    std::vector<char*> merged;
    if (envp != nullptr)
    {
        for (char** entry = environ; *entry != nullptr; entry++) environment.emplace_back(*entry);
        for (const char* const* entry = envp; *entry != nullptr; entry++)
        {
            size_t key = strcspn(*entry, "=");
            if ((*entry)[key] != '=' || key == 0)
            {
                *error = -EINVAL;
                return nullptr;
            }
            bool replaced = false;
            for (std::string& existing : environment)
            {
                if (existing.compare(0, key, *entry, key) != 0 || existing[key] != '=') continue;
                existing = *entry;
                replaced = true;
                break;
            }
            if (!replaced) environment.emplace_back(*entry);
        }
        for (std::string& entry : environment) merged.push_back(entry.data());
        merged.push_back(nullptr);
    }

    auto* child = new (std::nothrow) Child();
    if (child == nullptr)
    {
        *error = -ENOMEM;
        return nullptr;
    }
    int pipes[4][2] = { { -1, -1 }, { -1, -1 }, { -1, -1 }, { -1, -1 } };
    int exec_error[2] = { -1, -1 };
    int null_fd = -1;
    auto cleanup = [&]()
    {
        for (auto& ends : pipes) for (int& fd : ends) close_fd(fd);
        for (int& fd : exec_error) close_fd(fd);
        close_fd(null_fd);
    };
    bool ready = true;
    for (int stream = 0; stream < 4 && ready; stream++)
        if (stream == 3 ? control : redirect) ready = pipe_fds(pipes[stream]);
    if (ready && !redirect)
    {
        null_fd = open("/dev/null", O_RDWR | O_CLOEXEC);
        ready = null_fd >= 0;
        if (ready && null_fd < 4)
        {
            int moved = fcntl(null_fd, F_DUPFD_CLOEXEC, 4);
            ready = moved >= 0;
            if (ready) { close(null_fd); null_fd = moved; }
        }
    }
    if (ready) ready = pipe_fds(exec_error);
    for (int stream = 0; stream < 4 && ready; stream++)
    {
        int own = pipes[stream][stream == 0 ? 1 : 0];
        if (own < 0) continue;
        int flags = fcntl(own, F_GETFL);
        ready = flags >= 0 && fcntl(own, F_SETFL, flags | O_NONBLOCK) == 0;
    }
    if (!ready)
    {
        *error = -errno;
        cleanup();
        delete child;
        return nullptr;
    }

    // Compute the fallback bound before fork: the child performs no heap
    // allocation and takes no locks held by other threads in the parent.
    long open_max = sysconf(_SC_OPEN_MAX);
    rlimit limit{};
    if (getrlimit(RLIMIT_NOFILE, &limit) == 0 && limit.rlim_max != RLIM_INFINITY)
        open_max = limit.rlim_max > INT_MAX ? INT_MAX : static_cast<long>(limit.rlim_max);
    int max_fd = open_max > 0 && open_max < INT_MAX ? static_cast<int>(open_max) : INT_MAX;
    child->pid = fork();
    if (child->pid == 0)
    {
        sigset_t empty;
        sigemptyset(&empty);
        sigprocmask(SIG_SETMASK, &empty, nullptr);
        struct sigaction action{};
        action.sa_handler = SIG_DFL;
        sigemptyset(&action.sa_mask);
        sigaction(SIGPIPE, &action, nullptr);
        if (cwd != nullptr && chdir(cwd) != 0) child_error(exec_error[1], errno);
        for (int stream = 0; stream < 3; stream++)
        {
            int source = redirect ? pipes[stream][stream == 0 ? 0 : 1] : null_fd;
            if (dup2(source, stream) < 0) child_error(exec_error[1], errno);
        }
        if (control && dup2(pipes[3][1], 3) < 0) child_error(exec_error[1], errno);
        close_other_fds(control ? 4 : 3, exec_error[1], max_fd);
        if (envp != nullptr) environ = merged.data();
        execvp(argv[0], const_cast<char* const*>(argv));
        child_error(exec_error[1], errno);
    }
    if (child->pid < 0)
    {
        *error = -errno;
        cleanup();
        delete child;
        return nullptr;
    }

    close_fd(exec_error[1]);
    for (int stream = 0; stream < 4; stream++)
    {
        int own = stream == 0 ? 1 : 0;
        close_fd(pipes[stream][1 - own]);
        child->streams[stream] = pipes[stream][own];
        pipes[stream][own] = -1;
    }
    int failure = 0;
    size_t received = 0;
    while (received < sizeof(failure))
    {
        ssize_t count = read(exec_error[0], reinterpret_cast<char*>(&failure) + received, sizeof(failure) - received);
        if (count < 0 && errno == EINTR) continue;
        if (count == 0) break;
        if (count < 0) { failure = errno; kill(child->pid, SIGKILL); break; }
        received += static_cast<size_t>(count);
    }
    cleanup();
    if (failure != 0)
    {
        *error = -failure;
        while (waitpid(child->pid, nullptr, 0) < 0 && errno == EINTR) {}
        c3proc_destroy(child);
        return nullptr;
    }
    child->control_handle = control ? 3 : -1;
    *error = 0;
    return child;
}

int32_t c3proc_pid(void* process) { return static_cast<Child*>(process)->pid; }

int32_t c3proc_read(void* process, int32_t stream, uint8_t* buffer, int32_t size)
{
    if (stream < 1 || stream > 3 || size < 0) return -EINVAL;
    int fd = static_cast<Child*>(process)->streams[stream];
    if (fd < 0) return -EPIPE;
    ssize_t count;
    do count = read(fd, buffer, static_cast<size_t>(size)); while (count < 0 && errno == EINTR);
    return count < 0 ? -errno : count == 0 && size != 0 ? -EPIPE : static_cast<int32_t>(count);
}

int32_t c3proc_write(void* process, const uint8_t* buffer, int32_t size)
{
    if (size < 0) return -EINVAL;
    int fd = static_cast<Child*>(process)->streams[0];
    if (fd < 0) return -EPIPE;
    ssize_t count;
    do count = write(fd, buffer, static_cast<size_t>(size)); while (count < 0 && errno == EINTR);
    return count < 0 ? -errno : static_cast<int32_t>(count);
}

int32_t c3proc_write_all(void* process, const uint8_t* buffer, int32_t size, int32_t timeout_ms)
{
    int32_t written = 0;
    while (written < size)
    {
        int32_t result = c3proc_write(process, buffer + written, size - written);
        if (result > 0) { written += result; continue; }
        if (result != -EAGAIN) return written > 0 ? written : result;
        pollfd pipe{ static_cast<Child*>(process)->streams[0], POLLOUT, 0 };
        int64_t deadline = milliseconds() + timeout_ms;
        int remaining = timeout_ms;
        do
        {
            result = poll(&pipe, 1, remaining);
            if (result < 0 && errno == EINTR && timeout_ms >= 0)
            {
                int64_t left = deadline - milliseconds();
                remaining = left > 0 ? static_cast<int>(left) : 0;
            }
        } while (result < 0 && errno == EINTR);
        if (result == 0) return written > 0 ? written : -ETIMEDOUT;
        if (result < 0) return written > 0 ? written : -errno;
        if (pipe.revents & (POLLERR | POLLHUP | POLLNVAL)) return written > 0 ? written : -EPIPE;
    }
    return written;
}

int32_t c3proc_close(void* process, int32_t stream)
{
    if (stream < 0 || stream > 3) return -EINVAL;
    close_fd(static_cast<Child*>(process)->streams[stream]);
    return 0;
}

int32_t c3proc_wait(void* process, int32_t timeout_ms)
{
    auto* child = static_cast<Child*>(process);
    int64_t deadline = milliseconds() + timeout_ms;
    while (!child->exited)
    {
        int status = 0;
        pid_t result = waitpid(child->pid, &status, WNOHANG);
        if (result < 0)
        {
            if (errno == EINTR) continue;
            return -errno;
        }
        if (result > 0)
        {
            child->exited = true;
            child->exit_code = WIFEXITED(status) ? WEXITSTATUS(status) : 128 + WTERMSIG(status);
            break;
        }
        int64_t left = deadline - milliseconds();
        if (timeout_ms >= 0 && left <= 0) return -ETIMEDOUT;
        timespec pause{ 0, static_cast<long>((timeout_ms < 0 || left > 10 ? 10 : left) * 1000000) };
        nanosleep(&pause, nullptr);
    }
    return child->exit_code;
}

int32_t c3proc_kill(void* process)
{
    auto* child = static_cast<Child*>(process);
    int32_t result = c3proc_wait(process, 0);
    if (result >= 0) return 0;
    if (result != -ETIMEDOUT) return result;
    return kill(child->pid, SIGKILL) == 0 ? 0 : -errno;
}

void c3proc_destroy(void* process)
{
    auto* child = static_cast<Child*>(process);
    if (child == nullptr) return;
    for (int& fd : child->streams) close_fd(fd);
    if (!child->exited && child->pid > 0)
        while (waitpid(child->pid, nullptr, WNOHANG) < 0 && errno == EINTR) {}
    delete child;
}

int64_t c3proc_control_handle(void* process) { return static_cast<Child*>(process)->control_handle; }

int32_t c3proc_write_fd(int64_t handle, const uint8_t* buffer, int32_t size)
{
    if (handle < 0 || handle > INT_MAX || size < 0) return -EINVAL;
    int32_t written = 0;
    do
    {
        ssize_t count = write(static_cast<int>(handle), buffer + written, static_cast<size_t>(size - written));
        if (count < 0 && errno == EINTR) continue;
        if (count < 0) return -errno;
        if (count == 0) return size == 0 ? 0 : -EPIPE;
        written += static_cast<int32_t>(count);
    } while (written < size);
    return written;
}

void c3proc_close_fd(int64_t handle)
{
    if (handle >= 0 && handle <= INT_MAX) close(static_cast<int>(handle));
}

const char* c3proc_strerror(int32_t error) { return strerror(-error); }
void c3proc_errors(int32_t* would_block, int32_t* broken_pipe, int32_t* timed_out)
{
    *would_block = -EAGAIN;
    *broken_pipe = -EPIPE;
    *timed_out = -ETIMEDOUT;
}
void c3proc_bind_to_parent(void) { setpgid(0, 0); signal(SIGPIPE, SIG_IGN); }
void c3proc_kill_group(int32_t pid) { if (pid > 0) kill(-pid, SIGKILL); }
