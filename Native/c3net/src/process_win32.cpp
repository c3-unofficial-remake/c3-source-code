// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

#include "c3proc.h"

#include <string>
#include <vector>
#include <windows.h>

namespace
{
    struct Child
    {
        HANDLE process = nullptr;
        DWORD pid = 0;
        // This process's ends of stdin, stdout, stderr and control output.
        HANDLE streams[4] = { nullptr, nullptr, nullptr, nullptr };
        int64_t control_handle = -1;
    };

    constexpr DWORD KilledExitCode = 137;
    constexpr DWORD PipeBytes = 64 * 1024;

    int32_t last_error() { return -static_cast<int32_t>(GetLastError()); }

    std::wstring wide(const char* text)
    {
        int length = MultiByteToWideChar(CP_UTF8, 0, text, -1, nullptr, 0);
        if (length <= 1) return std::wstring();
        std::wstring result(length, L'\0');
        MultiByteToWideChar(CP_UTF8, 0, text, -1, result.data(), length);
        result.resize(length - 1);
        return result;
    }

    // CommandLineToArgvW's quoting, as C3CommandLine.Quote writes it.
    void append_quoted(std::wstring& line, const std::wstring& argument)
    {
        if (!argument.empty() && argument.find_first_of(L" \t\n\v\"") == std::wstring::npos)
        {
            line += argument;
            return;
        }

        line += L'"';
        size_t backslashes = 0;
        for (wchar_t character : argument)
        {
            if (character == L'\\')
            {
                backslashes++;
                continue;
            }

            line.append(character == L'"' ? backslashes * 2 + 1 : backslashes, L'\\');
            line += character;
            backslashes = 0;
        }
        line.append(backslashes * 2, L'\\');
        line += L'"';
    }

    void close(HANDLE& handle)
    {
        if (handle != nullptr && handle != INVALID_HANDLE_VALUE) CloseHandle(handle);
        handle = nullptr;
    }

    // An inheritable child end and this process's own end of one pipe.
    bool pipe(HANDLE& child, HANDLE& own, bool child_reads)
    {
        SECURITY_ATTRIBUTES inherit{ sizeof(SECURITY_ATTRIBUTES), nullptr, TRUE };
        HANDLE read = nullptr;
        HANDLE write = nullptr;
        if (!CreatePipe(&read, &write, &inherit, PipeBytes)) return false;
        child = child_reads ? read : write;
        own = child_reads ? write : read;
        // Writes to the child never block: a full pipe writes nothing.
        DWORD mode = PIPE_NOWAIT;
        return SetHandleInformation(own, HANDLE_FLAG_INHERIT, 0) &&
            (!child_reads || SetNamedPipeHandleState(own, &mode, nullptr, nullptr));
    }
}

void* c3proc_start(const char* const* argv, const char* const* envp, const char* cwd, int32_t redirect, int32_t control, int32_t* error)
{
    if (envp != nullptr)
    {
        *error = -static_cast<int32_t>(ERROR_NOT_SUPPORTED);
        return nullptr;
    }

    std::wstring line;
    for (const char* const* argument = argv; *argument != nullptr; argument++)
    {
        if (!line.empty()) line += L' ';
        append_quoted(line, wide(*argument));
    }

    auto* child = new Child();
    HANDLE ends[4] = { nullptr, nullptr, nullptr, nullptr };
    bool ready = true;
    if (redirect)
    {
        for (int stream = 0; stream < 3 && ready; stream++)
            ready = pipe(ends[stream], child->streams[stream], stream == 0);
    }
    else
    {
        SECURITY_ATTRIBUTES inherit{ sizeof(SECURITY_ATTRIBUTES), nullptr, TRUE };
        for (int stream = 0; stream < 3 && ready; stream++)
        {
            ends[stream] = CreateFileW(L"NUL", stream == 0 ? GENERIC_READ : GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE, &inherit, OPEN_EXISTING, 0, nullptr);
            ready = ends[stream] != INVALID_HANDLE_VALUE;
        }
    }

    if (ready && control) ready = pipe(ends[3], child->streams[3], false);
    if (ready && control) child->control_handle = static_cast<int64_t>(reinterpret_cast<uintptr_t>(ends[3]));

    // Only the child ends are inherited, including control when requested.
    SIZE_T size = 0;
    InitializeProcThreadAttributeList(nullptr, 1, 0, &size);
    std::vector<unsigned char> attributes(size);
    auto* list = reinterpret_cast<LPPROC_THREAD_ATTRIBUTE_LIST>(attributes.data());
    bool listed = ready && InitializeProcThreadAttributeList(list, 1, 0, &size);
    ready = listed &&
        UpdateProcThreadAttribute(list, 0, PROC_THREAD_ATTRIBUTE_HANDLE_LIST, ends, sizeof(HANDLE) * (control ? 4 : 3), nullptr, nullptr);

    PROCESS_INFORMATION started{};
    if (ready)
    {
        STARTUPINFOEXW startup{};
        startup.StartupInfo.cb = sizeof(startup);
        startup.StartupInfo.dwFlags = STARTF_USESTDHANDLES | STARTF_USESHOWWINDOW;
        startup.StartupInfo.wShowWindow = SW_HIDE;
        startup.StartupInfo.hStdInput = ends[0];
        startup.StartupInfo.hStdOutput = ends[1];
        startup.StartupInfo.hStdError = ends[2];
        startup.lpAttributeList = list;
        std::wstring directory = cwd != nullptr ? wide(cwd) : std::wstring();
        ready = CreateProcessW(nullptr, line.data(), nullptr, nullptr, TRUE,
            CREATE_NEW_PROCESS_GROUP | CREATE_UNICODE_ENVIRONMENT | EXTENDED_STARTUPINFO_PRESENT, nullptr,
            cwd != nullptr ? directory.c_str() : nullptr, &startup.StartupInfo, &started);
    }

    *error = ready ? 0 : last_error();
    if (listed) DeleteProcThreadAttributeList(list);
    for (HANDLE& end : ends) close(end);
    if (!ready)
    {
        for (HANDLE& own : child->streams) close(own);
        delete child;
        return nullptr;
    }

    CloseHandle(started.hThread);
    child->process = started.hProcess;
    child->pid = started.dwProcessId;
    return child;
}

int64_t c3proc_control_handle(void* process) { return static_cast<Child*>(process)->control_handle; }

int32_t c3proc_write_fd(int64_t handle, const uint8_t* buffer, int32_t size)
{
    if (handle == -1 || handle == 0 || size < 0) return -static_cast<int32_t>(ERROR_INVALID_PARAMETER);
    HANDLE pipe = reinterpret_cast<HANDLE>(static_cast<uintptr_t>(handle));
    int32_t total = 0;
    do
    {
        DWORD written = 0;
        if (!WriteFile(pipe, buffer + total, static_cast<DWORD>(size - total), &written, nullptr))
            return GetLastError() == ERROR_NO_DATA ? -static_cast<int32_t>(ERROR_BROKEN_PIPE) : last_error();
        if (written == 0) return size == 0 ? 0 : -static_cast<int32_t>(ERROR_BROKEN_PIPE);
        total += static_cast<int32_t>(written);
    } while (total < size);
    return total;
}

void c3proc_close_fd(int64_t handle)
{
    if (handle != -1 && handle != 0) CloseHandle(reinterpret_cast<HANDLE>(static_cast<uintptr_t>(handle)));
}

int32_t c3proc_pid(void* process) { return static_cast<int32_t>(static_cast<Child*>(process)->pid); }

int32_t c3proc_read(void* process, int32_t stream, uint8_t* buffer, int32_t size)
{
    HANDLE pipe = static_cast<Child*>(process)->streams[stream];
    if (pipe == nullptr) return -static_cast<int32_t>(ERROR_BROKEN_PIPE);
    DWORD available = 0;
    if (!PeekNamedPipe(pipe, nullptr, 0, nullptr, &available, nullptr)) return last_error();
    if (available == 0) return -static_cast<int32_t>(ERROR_NO_DATA);
    DWORD read = 0;
    if (!ReadFile(pipe, buffer, available < static_cast<DWORD>(size) ? available : static_cast<DWORD>(size), &read, nullptr))
        return last_error();
    return static_cast<int32_t>(read);
}

int32_t c3proc_write(void* process, const uint8_t* buffer, int32_t size)
{
    HANDLE pipe = static_cast<Child*>(process)->streams[0];
    if (pipe == nullptr) return -static_cast<int32_t>(ERROR_BROKEN_PIPE);
    DWORD written = 0;
    // ERROR_NO_DATA: the child closed its end.
    if (!WriteFile(pipe, buffer, static_cast<DWORD>(size), &written, nullptr))
        return GetLastError() == ERROR_NO_DATA ? -static_cast<int32_t>(ERROR_BROKEN_PIPE) : last_error();
    return written == 0 ? -static_cast<int32_t>(ERROR_NO_DATA) : static_cast<int32_t>(written);
}

// The pipe waits for room for the call's length: an anonymous pipe has no
// readiness to wait on, so its write blocks instead; a child that stops
// reading is killed by its caller, which fails the write.
int32_t c3proc_write_all(void* process, const uint8_t* buffer, int32_t size, int32_t)
{
    HANDLE pipe = static_cast<Child*>(process)->streams[0];
    if (pipe == nullptr) return -static_cast<int32_t>(ERROR_BROKEN_PIPE);
    DWORD wait = PIPE_WAIT, nowait = PIPE_NOWAIT;
    if (!SetNamedPipeHandleState(pipe, &wait, nullptr, nullptr)) return last_error();
    DWORD written = 0;
    BOOL ok = WriteFile(pipe, buffer, static_cast<DWORD>(size), &written, nullptr);
    DWORD error = ok ? ERROR_SUCCESS : GetLastError();
    SetNamedPipeHandleState(pipe, &nowait, nullptr, nullptr);
    if (!ok && written == 0)
        return error == ERROR_NO_DATA ? -static_cast<int32_t>(ERROR_BROKEN_PIPE) : -static_cast<int32_t>(error);
    return static_cast<int32_t>(written);
}

int32_t c3proc_close(void* process, int32_t stream)
{
    close(static_cast<Child*>(process)->streams[stream]);
    return 0;
}

int32_t c3proc_wait(void* process, int32_t timeout_ms)
{
    HANDLE handle = static_cast<Child*>(process)->process;
    DWORD result = WaitForSingleObject(handle, timeout_ms < 0 ? INFINITE : static_cast<DWORD>(timeout_ms));
    if (result == WAIT_TIMEOUT) return -static_cast<int32_t>(WAIT_TIMEOUT);
    if (result != WAIT_OBJECT_0) return last_error();
    DWORD code = 0;
    if (!GetExitCodeProcess(handle, &code)) return last_error();
    return static_cast<int32_t>(code & 0x7fffffff);
}

int32_t c3proc_kill(void* process)
{
    HANDLE handle = static_cast<Child*>(process)->process;
    if (WaitForSingleObject(handle, 0) == WAIT_OBJECT_0) return 0;
    return TerminateProcess(handle, KilledExitCode) ? 0 : last_error();
}

void c3proc_destroy(void* process)
{
    auto* child = static_cast<Child*>(process);
    if (child == nullptr) return;
    for (HANDLE& own : child->streams) close(own);
    close(child->process);
    delete child;
}

const char* c3proc_strerror(int32_t error)
{
    thread_local char message[512];
    DWORD length = FormatMessageA(FORMAT_MESSAGE_FROM_SYSTEM | FORMAT_MESSAGE_IGNORE_INSERTS, nullptr,
        static_cast<DWORD>(-error), 0, message, sizeof(message), nullptr);
    while (length > 0 && (message[length - 1] == '\r' || message[length - 1] == '\n' || message[length - 1] == '.'))
        length--;
    message[length] = '\0';
    return message;
}

void c3proc_errors(int32_t* would_block, int32_t* broken_pipe, int32_t* timed_out)
{
    *would_block = -static_cast<int32_t>(ERROR_NO_DATA);
    *broken_pipe = -static_cast<int32_t>(ERROR_BROKEN_PIPE);
    *timed_out = -static_cast<int32_t>(WAIT_TIMEOUT);
}

void c3proc_bind_to_parent(void)
{
}

void c3proc_kill_group(int32_t pid)
{
    (void)pid;
}

int32_t c3proc_open(const char* program, const char* command_line)
{
    std::wstring application = wide(program);
    // CreateProcessW may write to the command line, and its first token is argv[0].
    std::wstring line = L"\"" + application + L"\" " + wide(command_line);
    STARTUPINFOW startup{};
    startup.cb = sizeof(startup);
    PROCESS_INFORMATION started{};
    if (!CreateProcessW(nullptr, line.data(), nullptr, nullptr, FALSE, 0, nullptr, nullptr, &startup, &started))
        return last_error();
    CloseHandle(started.hThread);
    CloseHandle(started.hProcess);
    return 0;
}
