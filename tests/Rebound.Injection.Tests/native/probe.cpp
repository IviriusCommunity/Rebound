#include <windows.h>
#include "../../../src/core/forge/hooks/common/InjectionLifetime.h"

static HMODULE module;
static HANDLE stopEvent;
static volatile LONG active = 0;
extern "C" __declspec(dllexport) int ReboundProbeState() { return InterlockedCompareExchange(&active, 0, 0); }

static DWORD WINAPI Coordinate(LPVOID) {
    Rebound::InjectionLifetime lifetime(module, stopEvent);
    if (lifetime.IsActive()) InterlockedExchange(&active, 1);
    lifetime.Wait();
    InterlockedExchange(&active, 0);
    lifetime.Close();
    CloseHandle(stopEvent);
    FreeLibraryAndExitThread(module, 0);
}

BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, LPVOID) {
    if (reason != DLL_PROCESS_ATTACH) return TRUE;
    module = instance;
    DisableThreadLibraryCalls(instance);
    stopEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    if (!stopEvent) return FALSE;
    HANDLE thread = CreateThread(nullptr, 0, Coordinate, nullptr, 0, nullptr);
    if (!thread) { CloseHandle(stopEvent); return FALSE; }
    CloseHandle(thread);
    return TRUE;
}
