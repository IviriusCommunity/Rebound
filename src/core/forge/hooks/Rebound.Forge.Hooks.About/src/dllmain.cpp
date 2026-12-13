// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

#include "pch.h"
#include <windows.h>
#include <tlhelp32.h>
#include <stdio.h>
#include <shlobj.h>
#include <fstream>
#include <sstream>
#include <string>
#include <atomic>
#include <shellapi.h>
#include <shobjidl.h>
#include <objbase.h>
#include <cwctype>
#include <appmodel.h>
#include <vector>
#include <cstdarg>
#include "MinHook.h"
#include "../../common/InjectionLifetime.h"
#include "../../common/LazyDllNotifier.h"

static const wchar_t* REBOUND_DLL_INJECTION_PIPE = L"\\\\.\\pipe\\REBOUND_DLL_INJECTION";

enum class LifecycleState
{
    Starting,
    Running,
    Stopping,
    Stopped
};

static HMODULE g_moduleHandle = nullptr;

static HANDLE g_shutdownEvent = nullptr;
static HANDLE g_initThread = nullptr;
static HANDLE g_pipeThread = nullptr;
static HANDLE g_shutdownThread = nullptr;
static ATOM g_instanceAtom = 0;

static constexpr wchar_t kHookInstanceAtom[] = L"Rebound.About_ShellAboutHook";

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

// Pinned shell32.dll module handle kept mapped while ShellAbout hooks are active.
// Owned by InstallShell32Hooks and released by the shutdown coordinator after draining callbacks.
static HMODULE g_shell32Module = nullptr;
static Rebound::LazyDllNotifier g_shell32Notifier;

// ---------------------------------------------------------------------------
// Hooked function signatures
// ---------------------------------------------------------------------------

using ShellAboutW_t = BOOL(WINAPI*)(
    HWND, LPCWSTR, LPCWSTR, HICON);

using ShellAboutA_t = BOOL(WINAPI*)(
    HWND, LPCSTR, LPCSTR, HICON);

static ShellAboutW_t g_originalShellAboutW = nullptr;
static ShellAboutA_t g_originalShellAboutA = nullptr;

static constexpr wchar_t REBOUND_ABOUT_AUMID[] = L"Rebound.About_rcz2tbwv5qzb8!App";

// Set while this thread is inside our own activation call, so that anything
// the activation path launches is never redirected again.
static thread_local bool t_inRedirect = false;

/// <summary>
/// Activates Rebound About through its package identity.
/// A packaged WinUI 3 app must be activated, never started with a plain
/// CreateProcess on its exe, or it runs without identity and exits.
/// </summary>
static HRESULT ActivateReboundAbout(DWORD* processIdOut = nullptr)
{
    if (processIdOut)
        *processIdOut = 0;

    const HRESULT initResult =
        CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);

    const bool mustUninitialize =
        SUCCEEDED(initResult);

    if (FAILED(initResult) &&
        initResult != RPC_E_CHANGED_MODE)
    {
        return initResult;
    }

    IApplicationActivationManager* manager = nullptr;

    HRESULT hr = CoCreateInstance(
        CLSID_ApplicationActivationManager,
        nullptr,
        CLSCTX_LOCAL_SERVER,
        IID_PPV_ARGS(&manager));

    if (SUCCEEDED(hr))
    {
        // Transfer foreground activation permission to the
        // Application Activation Manager's COM server.
        const HRESULT foregroundHr =
            CoAllowSetForegroundWindow(manager, nullptr);

        DWORD processId = 0;

        hr = manager->ActivateApplication(
            REBOUND_ABOUT_AUMID,
            nullptr,
            AO_NONE,
            &processId);

        if (SUCCEEDED(hr) && processIdOut)
            *processIdOut = processId;

        manager->Release();
    }

    if (mustUninitialize)
        CoUninitialize();

    return hr;
}

/// <summary>
/// Opens a handle to some thread of the given process (for callers that
/// expect a valid PROCESS_INFORMATION.hThread).
/// </summary>
static HANDLE OpenAnyThreadOfProcess(DWORD processId, DWORD* threadIdOut)
{
    HANDLE snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);

    if (snapshot == INVALID_HANDLE_VALUE)
        return nullptr;

    HANDLE thread = nullptr;

    THREADENTRY32 entry{};
    entry.dwSize = sizeof(entry);

    if (Thread32First(snapshot, &entry))
    {
        do
        {
            if (entry.th32OwnerProcessID != processId)
                continue;

            thread = OpenThread(
                THREAD_QUERY_LIMITED_INFORMATION |
                SYNCHRONIZE |
                THREAD_SUSPEND_RESUME,
                FALSE,
                entry.th32ThreadID);

            if (thread)
            {
                if (threadIdOut)
                    *threadIdOut = entry.th32ThreadID;
                break;
            }
        } while (Thread32Next(snapshot, &entry));
    }

    CloseHandle(snapshot);
    return thread;
}

static bool IsRunning()
{
    return g_state.load(std::memory_order_acquire) ==
        LifecycleState::Running;
}

/// <summary>
/// Activates Rebound About in place of a winver launch. When the caller needs
/// a PROCESS_INFORMATION, it is filled with real handles to the activated
/// process so waiting/closing behaves like a normal launch.
/// </summary>
static bool RedirectWinverLaunch(PROCESS_INFORMATION* pi)
{
    if (t_inRedirect || !IsRunning())
        return false;

    t_inRedirect = true;

    DWORD processId = 0;
    const HRESULT hr = ActivateReboundAbout(&processId);

    if (SUCCEEDED(hr) && pi)
    {
        *pi = PROCESS_INFORMATION{};
        pi->dwProcessId = processId;

        if (processId != 0)
        {
            pi->hProcess = OpenProcess(
                PROCESS_QUERY_LIMITED_INFORMATION |
                SYNCHRONIZE |
                PROCESS_TERMINATE,
                FALSE,
                processId);

            pi->hThread = OpenAnyThreadOfProcess(
                processId, &pi->dwThreadId);
        }
    }

    t_inRedirect = false;
    return SUCCEEDED(hr);
}

static bool AnsiToWide(LPCSTR input, std::wstring& output)
{
    output.clear();

    if (!input)
        return true;

    const int length = MultiByteToWideChar(CP_ACP, 0, input, -1, nullptr, 0);

    if (length <= 0)
        return false;

    output.resize(static_cast<size_t>(length));

    if (!MultiByteToWideChar(CP_ACP, 0, input, -1, output.data(), length))
        return false;

    output.resize(static_cast<size_t>(length) - 1);
    return true;
}

static size_t FirstArgumentEndW(const wchar_t* commandLine)
{
    bool quoted = false;
    size_t i = 0;

    while (commandLine && commandLine[i])
    {
        if (commandLine[i] == L'\\')
        {
            size_t j = i;
            while (commandLine[j] == L'\\')
                ++j;

            if (commandLine[j] == L'"')
            {
                if ((j - i) % 2 == 0)
                    quoted = !quoted;

                i = j + 1;
                continue;
            }

            i = j;
            continue;
        }

        if (commandLine[i] == L'"')
        {
            quoted = !quoted;
            ++i;
            continue;
        }

        if (!quoted && iswspace(commandLine[i]))
            break;

        ++i;
    }

    return i;
}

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

static bool VerifyPipeServerSession(HANDLE pipe)
{
    ULONG serverPid = 0;
    if (!GetNamedPipeServerProcessId(pipe, &serverPid) || serverPid == 0)
        return false;

    DWORD serverSession = 0;
    DWORD currentSession = 0;
    if (!ProcessIdToSessionId(serverPid, &serverSession) ||
        !ProcessIdToSessionId(GetCurrentProcessId(), &currentSession))
        return false;

    return serverSession == currentSession;
}

/// <summary>
/// Send a message to a named pipe server.
/// </summary>
/// <param name="pipeServer">
/// The address of the named pipe server.
/// </param>
/// <param name="message">
/// The message to be sent to the server.
/// </param>
/// <returns>
/// True if the message is sent. Otherwise false.
/// </returns>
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

    if (!VerifyPipeServerSession(hPipe))
    {
        CloseHandle(hPipe);
        return false;
    }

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

// ---------------------------------------------------------------------------
// ShellAbout hooks
// ---------------------------------------------------------------------------

static BOOL WINAPI ShellAboutW_Hook(
    HWND hwnd,
    LPCWSTR app,
    LPCWSTR other,
    HICON icon)
{
    HookCallGuard guard;

    if (IsRunning() && !t_inRedirect && RedirectWinverLaunch(nullptr))
        return TRUE;

    return g_originalShellAboutW
        ? g_originalShellAboutW(hwnd, app, other, icon)
        : FALSE;
}

static BOOL WINAPI ShellAboutA_Hook(
    HWND hwnd,
    LPCSTR app,
    LPCSTR other,
    HICON icon)
{
    HookCallGuard guard;

    if (IsRunning() && !t_inRedirect && RedirectWinverLaunch(nullptr))
        return TRUE;

    return g_originalShellAboutA
        ? g_originalShellAboutA(hwnd, app, other, icon)
        : FALSE;
}

// ---------------------------------------------------------------------------
// Hook table
// ---------------------------------------------------------------------------

struct HookEntry
{
    const wchar_t* module;
    const char* name;
    void* detour;
    void** original;
    bool required;

    FARPROC target;
    bool created;
};

// Required hooks keep the previous behaviour (any failure aborts and shuts
// the DLL down cleanly). Optional ones are skipped if the export is missing
// or cannot be hooked on this Windows build.
static HookEntry g_hooks[] =
{
    { L"shell32.dll",   "ShellAboutW",   reinterpret_cast<void*>(&ShellAboutW_Hook),   reinterpret_cast<void**>(&g_originalShellAboutW),   true,  nullptr, false },
    { L"shell32.dll",   "ShellAboutA",   reinterpret_cast<void*>(&ShellAboutA_Hook),   reinterpret_cast<void**>(&g_originalShellAboutA),   true,  nullptr, false },
};

static bool InstallShell32Hooks(HMODULE shell32)
{
    g_shell32Module = shell32;

    // Mark early: if installation fails half-way, the shutdown coordinator
    // must still disable and remove whatever was already created.
    g_hooksInstalled.store(true, std::memory_order_release);

    for (HookEntry& hook : g_hooks)
    {
        hook.target = GetProcAddress(shell32, hook.name);

        if (!hook.target)
        {
            if (hook.required)
                return false;
            continue;
        }

        // Forwarded exports can resolve to a target another entry already
        // owns (for example WinExec). Hook each address once.
        bool duplicate = false;

        for (const HookEntry& other : g_hooks)
        {
            if (&other == &hook)
                break;

            if (other.created && other.target == hook.target)
            {
                duplicate = true;
                break;
            }
        }

        if (duplicate)
        {
            hook.target = nullptr;
            continue;
        }

        const ULONG_PTR hookIdent = reinterpret_cast<ULONG_PTR>(g_moduleHandle);

        if (MH_CreateHookEx(hookIdent, reinterpret_cast<LPVOID>(hook.target), hook.detour, hook.original) != MH_OK)
        {
            hook.target = nullptr;

            if (hook.required)
                return false;
            continue;
        }

        hook.created = true;
    }

    const ULONG_PTR hookIdent = reinterpret_cast<ULONG_PTR>(g_moduleHandle);

    for (HookEntry& hook : g_hooks)
    {
        if (!hook.created)
            continue;

        const MH_STATUS enableStatus = MH_QueueEnableHookEx(hookIdent, reinterpret_cast<LPVOID>(hook.target));

        if (enableStatus != MH_OK && hook.required)
            return false;
    }

    return MH_ApplyQueuedEx(hookIdent) == MH_OK;
}

static void OnShell32Loaded(HMODULE shell32, void*)
{
    const LifecycleState state = g_state.load(std::memory_order_acquire);
    if (state != LifecycleState::Starting && state != LifecycleState::Running)
    {
        FreeLibrary(shell32);
        return;
    }

    if (!InstallShell32Hooks(shell32))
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
        if (!InstallShell32Hooks(shell32))
        {
            RequestShutdown();
            return 1;
        }
    }
    else if (!g_shell32Notifier.Register(L"shell32.dll", 11, &OnShell32Loaded, nullptr))
    {
        shell32 = LoadLibraryW(L"shell32.dll");
        if (!shell32 || !InstallShell32Hooks(shell32))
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
                    msg.find("Rebound.Forge.Hooks.About.dll") != std::string::npos)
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

        // Back off on rejected/broken pipe so clients never spin at 100% CPU.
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

    // Ensure every thread inside ~HookCallGuard() has finished calling SetEvent.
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

        // Disable every hook before waiting for active callbacks.
        for (HookEntry& hook : g_hooks)
        {
            if (!hook.created)
                continue;

            MH_STATUS status = MH_DisableHookEx(hookIdent, reinterpret_cast<LPVOID>(hook.target));

            if (status != MH_OK && status != MH_ERROR_DISABLED)
            {
                OutputDebugStringW(
                    L"Rebound About hook: failed to disable; retaining DLL.\n");
                return 1;
            }
        }

        if (!WaitForCallbacksToDrain())
            return 1;

        // Remove hooks only after all callbacks have drained.
        for (HookEntry& hook : g_hooks)
        {
            if (!hook.created)
                continue;

            MH_STATUS status = MH_RemoveHookEx(hookIdent, reinterpret_cast<LPVOID>(hook.target));

            if (status != MH_OK)
            {
                OutputDebugStringW(
                    L"Rebound About hook: failed to remove; retaining DLL.\n");
                return 1;
            }

            hook.created = false;
        }

        g_hooksInstalled.store(false, std::memory_order_release);

        for (HookEntry& hook : g_hooks)
        {
            if (hook.original)
                *hook.original = nullptr;

            hook.target = nullptr;
        }

        // Allow any thread leaving a hook epilogue to return outside the DLL image.
        Sleep(100);
    }

    if (g_shell32Module)
    {
        FreeLibrary(g_shell32Module);
        g_shell32Module = nullptr;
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
    if (reason != DLL_PROCESS_ATTACH)
        return TRUE;

    DisableThreadLibraryCalls(hinstDLL);
    g_moduleHandle = hinstDLL;

    if (FindAtomW(kHookInstanceAtom) != 0)
        return FALSE;

    g_instanceAtom = AddAtomW(kHookInstanceAtom);
    if (g_instanceAtom == 0)
        return FALSE;

    g_shutdownEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    g_callbacksDrainedEvent = CreateEventW(nullptr, TRUE, TRUE, nullptr);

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
        nullptr, 0, ShutdownCoordinatorThread, nullptr, 0, nullptr);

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

    return TRUE;
}
