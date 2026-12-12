// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

#pragma once
#include <windows.h>
#include <cstdio>
#include <string>

namespace Rebound {

// Owns controller identity and a generation lease. Waiting here replaces a
// process-list snapshot every second in every injected DLL and process.
class InjectionLifetime {
public:
    InjectionLifetime(HMODULE module, HANDLE shutdown) : m_shutdown(shutdown) {
        wchar_t path[32768]{};
        DWORD length = GetModuleFileNameW(module, path, ARRAYSIZE(path));
        if (!length || length >= ARRAYSIZE(path)) return;
        std::wstring dll(path, length);
        auto separator = dll.find_last_of(L"\\/");
        if (separator == std::wstring::npos) return;
        auto directory = dll.substr(0, separator);
        m_context = directory + L"\\rebound-controller";
        m_lease = dll + L".active";
        m_changes = FindFirstChangeNotificationW(directory.c_str(), FALSE,
            FILE_NOTIFY_CHANGE_FILE_NAME | FILE_NOTIFY_CHANGE_LAST_WRITE);
        if (m_changes == INVALID_HANDLE_VALUE) return;
        m_active = ConnectWithinGrace();
    }

    InjectionLifetime(const InjectionLifetime&) = delete;
    InjectionLifetime& operator=(const InjectionLifetime&) = delete;

    ~InjectionLifetime() { Close(); }

    // FreeLibraryAndExitThread doesn't unwind C++ locals.
    void Close() {
        if (m_controller) { CloseHandle(m_controller); m_controller = nullptr; }
        if (m_changes != INVALID_HANDLE_VALUE) { FindCloseChangeNotification(m_changes); m_changes = INVALID_HANDLE_VALUE; }
        m_active = false;
        std::wstring().swap(m_context);
        std::wstring().swap(m_lease);
    }

    bool IsActive() const { return m_active; }

    void Wait() {
        while (m_active) {
            HANDLE handles[] = {m_shutdown, m_controller, m_changes};
            DWORD result = WaitForMultipleObjects(ARRAYSIZE(handles), handles, FALSE, INFINITE);
            if (result == WAIT_OBJECT_0 + 2) {
                // Re-arm before checking, so a later revoke can't be missed.
                if (!FindNextChangeNotification(m_changes) || !HasLease()) return;
            } else if (result == WAIT_OBJECT_0 + 1) {
                CloseHandle(m_controller);
                m_controller = nullptr;
                // Preserve the former three-second allowance for a controller restart.
                m_active = ConnectWithinGrace();
            } else {
                return; // Explicit shutdown or a failed wait.
            }
        }
    }

private:
    bool HasLease() const {
        DWORD attributes = GetFileAttributesW(m_lease.c_str());
        return attributes != INVALID_FILE_ATTRIBUTES && !(attributes & FILE_ATTRIBUTE_DIRECTORY);
    }

    bool OpenController() {
        HANDLE file = CreateFileW(m_context.c_str(), GENERIC_READ,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (file == INVALID_HANDLE_VALUE) return false;
        char contents[128]{};
        DWORD bytes = 0;
        BOOL read = ReadFile(file, contents, sizeof(contents) - 1, &bytes, nullptr);
        CloseHandle(file);
        unsigned long pid = 0;
        unsigned long long expectedCreation = 0;
        if (!read || sscanf_s(contents, "%lu %llu", &pid, &expectedCreation) != 2 || !pid)
            return false;
        HANDLE process = OpenProcess(SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
        if (!process) return false;
        FILETIME creation{}, exit{}, kernel{}, user{};
        if (!GetProcessTimes(process, &creation, &exit, &kernel, &user)) {
            CloseHandle(process);
            return false;
        }
        auto actualCreation = (static_cast<unsigned long long>(creation.dwHighDateTime) << 32)
            | creation.dwLowDateTime;
        if (actualCreation != expectedCreation || WaitForSingleObject(process, 0) != WAIT_TIMEOUT) {
            CloseHandle(process);
            return false;
        }
        m_controller = process;
        return true;
    }

    bool ConnectWithinGrace() {
        ULONGLONG deadline = GetTickCount64() + 3000;
        while (WaitForSingleObject(m_shutdown, 0) == WAIT_TIMEOUT && HasLease()) {
            if (OpenController()) return true;
            ULONGLONG now = GetTickCount64();
            if (now >= deadline) return false;
            HANDLE handles[] = {m_shutdown, m_changes};
            DWORD result = WaitForMultipleObjects(ARRAYSIZE(handles), handles, FALSE,
                static_cast<DWORD>(deadline - now));
            if (result != WAIT_OBJECT_0 + 1 || !FindNextChangeNotification(m_changes)) return false;
        }
        return false;
    }

    HANDLE m_shutdown;
    HANDLE m_controller = nullptr;
    HANDLE m_changes = INVALID_HANDLE_VALUE;
    std::wstring m_context;
    std::wstring m_lease;
    bool m_active = false;
};

} // namespace Rebound
