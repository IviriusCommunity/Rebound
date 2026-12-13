// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

#include "pch.h"
#include <windows.h>
#include <stdio.h>
#include <shlobj.h>
#include <fstream>
#include <sstream>
#include <string>
#include <atomic>
#include "MinHook.h"
#include "../../common/InjectionLifetime.h"
#include "../../common/LazyDllNotifier.h"

typedef void (WINAPI* RunFileDlg_t)(HWND, HICON, LPCWSTR, LPCWSTR, LPCWSTR, UINT);

static const wchar_t* REBOUND_SHELL_PIPE = L"\\\\.\\pipe\\REBOUND_SHELL_ACTIONS";
static const wchar_t* REBOUND_DLL_INJECTION_PIPE = L"\\\\.\\pipe\\REBOUND_DLL_INJECTION";

enum class LifecycleState
{
    Starting,
    Running,
    Stopping,
    Stopped
};

static HMODULE g_moduleHandle = nullptr;
static HMODULE g_shell32 = nullptr;
static FARPROC g_hookTarget = nullptr;
static Rebound::LazyDllNotifier g_shell32Notifier;

static HANDLE g_shutdownEvent = nullptr;
static HANDLE g_initThread = nullptr;
static HANDLE g_pipeThread = nullptr;
static HANDLE g_shutdownThread = nullptr;
static ATOM g_instanceAtom = 0;

static constexpr wchar_t kHookInstanceAtom[] = L"ReboundShell_RunHook";

static std::atomic<LifecycleState> g_state{
    LifecycleState::Starting
};

// Operational state for diagnostics; loading the DLL alone doesn't mean its hooks are ready.
extern "C" __declspec(dllexport) DWORD WINAPI ReboundGetState()
{
    return static_cast<DWORD>(g_state.load(std::memory_order_acquire));
}

static std::atomic<bool> g_hooksInstalled{ false };

static SRWLOCK g_drainLock = SRWLOCK_INIT;
static HANDLE g_callbacksDrainedEvent = nullptr;
static std::atomic<unsigned long> g_activeCallbacks{ 0 };

static RunFileDlg_t g_originalRunFileDlg = nullptr;

static void RequestShutdown()
{
    LifecycleState state = g_state.load(std::memory_order_acquire);

    while (state != LifecycleState::Stopping &&
        state != LifecycleState::Stopped)
    {
        if (g_state.compare_exchange_weak(
            state,
            LifecycleState::Stopping,
            std::memory_order_acq_rel,
            std::memory_order_acquire))
        {
            break;
        }
    }

    if (state != LifecycleState::Stopped && g_shutdownEvent)
        SetEvent(g_shutdownEvent);
}

class HookCallGuard
{
public:
    HookCallGuard()
    {
        AcquireSRWLockExclusive(&g_drainLock);
        if (g_activeCallbacks.fetch_add(1, std::memory_order_acq_rel) == 0 && g_callbacksDrainedEvent)
            ResetEvent(g_callbacksDrainedEvent);
        ReleaseSRWLockExclusive(&g_drainLock);
    }

    ~HookCallGuard()
    {
        AcquireSRWLockExclusive(&g_drainLock);
        if (g_activeCallbacks.fetch_sub(1, std::memory_order_acq_rel) == 1 && g_callbacksDrainedEvent)
            SetEvent(g_callbacksDrainedEvent);
        ReleaseSRWLockExclusive(&g_drainLock);
    }

    HookCallGuard(const HookCallGuard&) = delete;
    HookCallGuard& operator=(const HookCallGuard&) = delete;
};

static bool VerifyPipeServerSession(HANDLE pipe, ULONG* serverPidOut = nullptr)
{
    ULONG serverPid = 0;
    if (!GetNamedPipeServerProcessId(pipe, &serverPid) || serverPid == 0)
        return false;

    DWORD serverSession = 0;
    DWORD currentSession = 0;
    if (!ProcessIdToSessionId(serverPid, &serverSession) ||
        !ProcessIdToSessionId(GetCurrentProcessId(), &currentSession))
        return false;

    if (serverSession != currentSession)
        return false;

    if (serverPidOut)
        *serverPidOut = serverPid;

    return true;
}

/// <summary>
/// Send a message to a named pipe server.
/// </summary>
static bool SendMessageToApp(const LPCWSTR& pipeServer, const std::wstring& message) {
    HANDLE hPipe = INVALID_HANDLE_VALUE;

    int retries = 0;
    while (retries < 10)
    {
        hPipe = CreateFileW(
            pipeServer,
            FILE_WRITE_DATA | FILE_WRITE_ATTRIBUTES | SYNCHRONIZE,
            0,
            nullptr,
            OPEN_EXISTING,
            SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION,
            nullptr);

        if (hPipe != INVALID_HANDLE_VALUE)
            break;

        if (GetLastError() != ERROR_PIPE_BUSY)
            return false;

        Sleep(50);
        retries++;
    }

    if (hPipe == INVALID_HANDLE_VALUE)
        return false;

    ULONG serverPid = 0;
    if (!VerifyPipeServerSession(hPipe, &serverPid))
    {
        CloseHandle(hPipe);
        return false;
    }
    AllowSetForegroundWindow(serverPid);

    DWORD bytesWritten = 0;
    std::string utf8Message;

    int size_needed = WideCharToMultiByte(CP_UTF8, 0, message.c_str(), -1, nullptr, 0, nullptr, nullptr);
    if (size_needed <= 0)
    {
        CloseHandle(hPipe);
        return false;
    }
    utf8Message.resize(static_cast<size_t>(size_needed));

    if (WideCharToMultiByte(
        CP_UTF8, 0,
        message.c_str(), -1,
        utf8Message.data(), size_needed,
        nullptr, nullptr) == 0) 
    {
        CloseHandle(hPipe);
        return false;
    }

    utf8Message.pop_back(); // Remove the null terminator.
    utf8Message += '\n';

    const BOOL ok = WriteFile(hPipe, utf8Message.data(), static_cast<DWORD>(utf8Message.size()), &bytesWritten, nullptr);
    CloseHandle(hPipe);
    return ok && bytesWritten == utf8Message.size();
}

static void WINAPI RunFileDlg_Hook(
    HWND hwnd, HICON icon, LPCWSTR path,
    LPCWSTR title, LPCWSTR prompt, UINT flags)
{
    HookCallGuard guard;

    if (g_state.load(std::memory_order_acquire) == LifecycleState::Running &&
        SendMessageToApp(REBOUND_SHELL_PIPE, L"RUN_DIALOG"))
    {
        return;
    }

    if (g_originalRunFileDlg)
        g_originalRunFileDlg(hwnd, icon, path, title, prompt, flags);
}

/// <summary>
/// Install the RunFileDlg function hook.
/// </summary>
static bool InstallRunFileDlgHook(HMODULE shell32) {
    g_shell32 = shell32;
    if (!g_shell32)
        return false;

    g_hookTarget = GetProcAddress(g_shell32, MAKEINTRESOURCEA(61));
    if (!g_hookTarget)
        return false;

    const ULONG_PTR hookIdent = reinterpret_cast<ULONG_PTR>(g_moduleHandle);

    MH_STATUS status = MH_CreateHookEx(
        hookIdent,
        reinterpret_cast<LPVOID>(g_hookTarget),
        reinterpret_cast<void*>(&RunFileDlg_Hook),
        reinterpret_cast<void**>(&g_originalRunFileDlg));

    if (status != MH_OK)
        return false;

    status = MH_EnableHookEx(hookIdent, reinterpret_cast<LPVOID>(g_hookTarget));
    if (status != MH_OK) {
        MH_RemoveHookEx(hookIdent, reinterpret_cast<LPVOID>(g_hookTarget));
        g_originalRunFileDlg = nullptr;
        return false;
    }

    g_hooksInstalled.store(true, std::memory_order_release);
    return true;
}

static void OnShell32Loaded(HMODULE shell32, void*)
{
    const LifecycleState state = g_state.load(std::memory_order_acquire);
    if (state != LifecycleState::Starting && state != LifecycleState::Running)
    {
        FreeLibrary(shell32);
        return;
    }

    if (!InstallRunFileDlgHook(shell32))
        RequestShutdown();
}

/// <summary>
/// Initialize API hooking in a separate thread.
/// </summary>
static DWORD WINAPI DeferredInitThread(LPVOID)
{
    if (g_state.load(std::memory_order_acquire) != LifecycleState::Starting)
        return 0;

    MH_STATUS status = MH_Initialize();

    if (status == MH_ERROR_ALREADY_INITIALIZED)
        status = MH_OK;

    if (status != MH_OK)
    {
        RequestShutdown();
        return 1;
    }

    // Shutdown may have been requested while initialization was running.
    if (g_state.load(std::memory_order_acquire) != LifecycleState::Starting)
        return 0;

    HMODULE shell32 = nullptr;
    if (GetModuleHandleExW(0, L"shell32.dll", &shell32) && shell32)
    {
        if (!InstallRunFileDlgHook(shell32))
        {
            RequestShutdown();
            return 1;
        }
    }
    else if (!g_shell32Notifier.Register(L"shell32.dll", 11, &OnShell32Loaded, nullptr))
    {
        shell32 = LoadLibraryW(L"shell32.dll");
        if (!shell32 || !InstallRunFileDlgHook(shell32))
        {
            RequestShutdown();
            return 1;
        }
    }

    LifecycleState expected = LifecycleState::Starting;

    // If shutdown already started, leave cleanup to the coordinator.
    g_state.compare_exchange_strong(
        expected,
        LifecycleState::Running,
        std::memory_order_release,
        std::memory_order_relaxed);

    return 0;
}

/// <summary>
/// Listens to the Rebound DLL injection named pipe for an uninject
/// command and uninjects the DLL on trigger.
/// </summary>
static DWORD WINAPI PipeListenerThread(LPVOID)
{
    constexpr wchar_t pipeName[] =
        L"\\\\.\\pipe\\REBOUND_DLL_INJECTION";

    DWORD reconnectBackoffMs = 500;

    while (WaitForSingleObject(g_shutdownEvent, 0) == WAIT_TIMEOUT)
    {
        HANDLE pipe = CreateFileW(
            pipeName,
            FILE_READ_DATA | FILE_READ_ATTRIBUTES | SYNCHRONIZE,
            0,
            nullptr,
            OPEN_EXISTING,
            FILE_FLAG_OVERLAPPED | SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION,
            nullptr);

        if (pipe == INVALID_HANDLE_VALUE)
        {
            if (GetLastError() == ERROR_PIPE_BUSY)
                WaitNamedPipeW(pipeName, 500);
            WaitForSingleObject(g_shutdownEvent, reconnectBackoffMs);
            if (reconnectBackoffMs < 2000)
                reconnectBackoffMs = (reconnectBackoffMs * 2 > 2000) ? 2000 : (reconnectBackoffMs * 2);
            continue;
        }

        if (!VerifyPipeServerSession(pipe))
        {
            CloseHandle(pipe);
            WaitForSingleObject(g_shutdownEvent, reconnectBackoffMs);
            if (reconnectBackoffMs < 2000)
                reconnectBackoffMs = (reconnectBackoffMs * 2 > 2000) ? 2000 : (reconnectBackoffMs * 2);
            continue;
        }

        HANDLE readEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);

        if (!readEvent)
        {
            CloseHandle(pipe);
            break;
        }

        std::string pending;
        bool receivedData = false;

        while (WaitForSingleObject(g_shutdownEvent, 0) == WAIT_TIMEOUT)
        {
            char buffer[512]{};
            DWORD bytesRead = 0;

            OVERLAPPED ov{};
            ov.hEvent = readEvent;

            ResetEvent(readEvent);

            BOOL success = ReadFile(
                pipe, buffer, sizeof(buffer) - 1, nullptr, &ov);

            if (!success)
            {
                DWORD error = GetLastError();

                if (error != ERROR_IO_PENDING)
                    break;

                HANDLE waits[] = { g_shutdownEvent, readEvent };

                DWORD result = WaitForMultipleObjects(
                    2, waits, FALSE, INFINITE);

                if (result != WAIT_OBJECT_0 + 1)
                {
                    CancelIoEx(pipe, &ov);
                    GetOverlappedResult(pipe, &ov, &bytesRead, TRUE);
                    break;
                }

                if (!GetOverlappedResult(pipe, &ov, &bytesRead, FALSE))
                    break;
            }
            else
            {
                if (!GetOverlappedResult(pipe, &ov, &bytesRead, FALSE))
                    break;
            }

            if (bytesRead == 0)
                break;

            receivedData = true;
            reconnectBackoffMs = 500;
            pending.append(buffer, bytesRead);

            if (pending.size() > 4096)
                break;

            size_t newlinePos = 0;
            bool shouldShutdown = false;
            while ((newlinePos = pending.find('\n')) != std::string::npos)
            {
                std::string msg = pending.substr(0, newlinePos);
                pending.erase(0, newlinePos + 1);

                const size_t lastNonWs = msg.find_last_not_of("\r\n \t");
                if (lastNonWs == std::string::npos)
                    msg.clear();
                else
                    msg.erase(lastNonWs + 1);

                if (msg.find("UNINJECT") != std::string::npos &&
                    msg.find("Rebound.Forge.Hooks.Run.dll") != std::string::npos)
                {
                    RequestShutdown();
                    shouldShutdown = true;
                    break;
                }
            }

            if (shouldShutdown)
                break;
        }

        CancelIoEx(pipe, nullptr);
        CloseHandle(readEvent);
        CloseHandle(pipe);

        if (WaitForSingleObject(g_shutdownEvent, 0) != WAIT_TIMEOUT)
            break;

        WaitForSingleObject(g_shutdownEvent, reconnectBackoffMs);
        if (!receivedData && reconnectBackoffMs < 2000)
            reconnectBackoffMs = (reconnectBackoffMs * 2 > 2000) ? 2000 : (reconnectBackoffMs * 2);
    }

    return 0;
}

static bool WaitForCallbacksToDrain()
{
    while (g_activeCallbacks.load(std::memory_order_acquire) != 0)
    {
        if (WaitForSingleObject(g_callbacksDrainedEvent, INFINITE)
            != WAIT_OBJECT_0)
        {
            return false;
        }
    }

    AcquireSRWLockExclusive(&g_drainLock);
    ReleaseSRWLockExclusive(&g_drainLock);
    return true;
}

static void WaitAndCloseThread(HANDLE& thread)
{
    if (!thread)
        return;

    WaitForSingleObject(thread, INFINITE);
    CloseHandle(thread);
    thread = nullptr;
}

static DWORD WINAPI ShutdownCoordinatorThread(LPVOID)
{
    Rebound::InjectionLifetime lifetime(g_moduleHandle, g_shutdownEvent);
    if (lifetime.IsActive())
    {
        g_initThread = CreateThread(
            nullptr, 0, DeferredInitThread, nullptr, 0, nullptr);
        g_pipeThread = CreateThread(
            nullptr, 0, PipeListenerThread, nullptr, 0, nullptr);
    }
    if (!g_initThread || !g_pipeThread)
        RequestShutdown();

    lifetime.Wait();
    RequestShutdown();

    // Stop and join every worker before removing the hook.
    WaitAndCloseThread(g_initThread);
    WaitAndCloseThread(g_pipeThread);

    // Unregister the DLL load notification and drain any deferred install callback first.
    g_shell32Notifier.UnregisterAndDrain();

    if (g_hooksInstalled.load(std::memory_order_acquire))
    {
        const ULONG_PTR hookIdent = reinterpret_cast<ULONG_PTR>(g_moduleHandle);

        MH_STATUS status = MH_DisableHookEx(hookIdent, reinterpret_cast<LPVOID>(g_hookTarget));

        if (status != MH_OK && status != MH_ERROR_DISABLED)
        {
            OutputDebugStringW(
                L"Rebound Run hook: failed to disable; retaining DLL.\n");
            return 1;
        }

        if (!WaitForCallbacksToDrain())
            return 1;

        status = MH_RemoveHookEx(hookIdent, reinterpret_cast<LPVOID>(g_hookTarget));

        if (status != MH_OK)
        {
            OutputDebugStringW(
                L"Rebound Run hook: failed to remove; retaining DLL.\n");
            return 1;
        }

        g_hooksInstalled.store(false, std::memory_order_release);
        g_originalRunFileDlg = nullptr;

        Sleep(100);
    }

    if (g_shell32)
    {
        FreeLibrary(g_shell32);
        g_shell32 = nullptr;
    }

    g_state.store(LifecycleState::Stopped, std::memory_order_release);

    if (g_instanceAtom != 0)
    {
        DeleteAtom(g_instanceAtom);
        g_instanceAtom = 0;
    }

    CloseHandle(g_callbacksDrainedEvent);
    g_callbacksDrainedEvent = nullptr;

    CloseHandle(g_shutdownEvent);
    g_shutdownEvent = nullptr;

    if (g_shutdownThread)
    {
        CloseHandle(g_shutdownThread);
        g_shutdownThread = nullptr;
    }

    lifetime.Close();
    FreeLibraryAndExitThread(g_moduleHandle, 0);
}

BOOL WINAPI DllMain(HINSTANCE hinstDLL, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        DisableThreadLibraryCalls(hinstDLL);

        g_moduleHandle = hinstDLL;

        if (FindAtomW(kHookInstanceAtom) != 0)
            return FALSE;

        g_instanceAtom = AddAtomW(kHookInstanceAtom);
        if (g_instanceAtom == 0)
            return FALSE;

        g_shutdownEvent = CreateEventW(
            nullptr, TRUE, FALSE, nullptr);

        g_callbacksDrainedEvent = CreateEventW(
            nullptr, TRUE, TRUE, nullptr);

        if (!g_shutdownEvent || !g_callbacksDrainedEvent)
        {
            if (g_shutdownEvent)
                CloseHandle(g_shutdownEvent);

            if (g_callbacksDrainedEvent)
                CloseHandle(g_callbacksDrainedEvent);

            DeleteAtom(g_instanceAtom);

            g_shutdownEvent = nullptr;
            g_callbacksDrainedEvent = nullptr;
            g_instanceAtom = 0;

            return FALSE;
        }

        g_shutdownThread = CreateThread(
            nullptr,
            0,
            ShutdownCoordinatorThread,
            nullptr,
            0,
            nullptr);

        if (!g_shutdownThread)
        {
            CloseHandle(g_callbacksDrainedEvent);
            CloseHandle(g_shutdownEvent);
            DeleteAtom(g_instanceAtom);

            g_callbacksDrainedEvent = nullptr;
            g_shutdownEvent = nullptr;
            g_instanceAtom = 0;

            return FALSE;
        }
    }

    // No hook operations, waits, or worker-thread cleanup under loader lock.
    return TRUE;
}
