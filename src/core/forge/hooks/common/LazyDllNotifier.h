// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

#pragma once
#include <windows.h>
#include <atomic>
#include <cstddef>

namespace Rebound {

struct LdrUnicodeString
{
    USHORT Length;
    USHORT MaximumLength;
    PWSTR Buffer;
};

struct LdrDllLoadedNotificationData
{
    ULONG Flags;
    const LdrUnicodeString* FullDllName;
    const LdrUnicodeString* BaseDllName;
    PVOID DllBase;
    ULONG SizeOfImage;
};

struct LdrDllUnloadedNotificationData
{
    ULONG Flags;
    const LdrUnicodeString* FullDllName;
    const LdrUnicodeString* BaseDllName;
    PVOID DllBase;
    ULONG SizeOfImage;
};

union LdrDllNotificationData
{
    LdrDllLoadedNotificationData Loaded;
    LdrDllUnloadedNotificationData Unloaded;
};

inline constexpr ULONG kLdrDllNotificationReasonLoaded = 1;

using LdrDllNotificationFn = VOID(CALLBACK*)(
    ULONG NotificationReason,
    const LdrDllNotificationData* NotificationData,
    PVOID Context);

using LdrRegisterDllNotificationFn = LONG(CALLBACK*)(
    ULONG Flags,
    LdrDllNotificationFn NotificationFunction,
    PVOID Context,
    PVOID* Cookie);

using LdrUnregisterDllNotificationFn = LONG(CALLBACK*)(
    PVOID Cookie);

// Watches for a target DLL to load via LdrRegisterDllNotification and invokes
// the install callback on a pre-allocated threadpool work item outside the OS loader lock.
class LazyDllNotifier
{
public:
    using OnLoadedFn = void(*)(HMODULE pinnedModule, void* context);

    LazyDllNotifier() = default;
    LazyDllNotifier(const LazyDllNotifier&) = delete;
    LazyDllNotifier& operator=(const LazyDllNotifier&) = delete;

    bool Register(const wchar_t* targetDllName, size_t targetDllNameLength, OnLoadedFn onLoaded, void* context)
    {
        if (!targetDllName || targetDllNameLength == 0 || !onLoaded)
            return false;

        HMODULE ntdll = GetModuleHandleW(L"ntdll.dll");
        if (!ntdll)
            return false;

        auto registerFn = reinterpret_cast<LdrRegisterDllNotificationFn>(
            GetProcAddress(ntdll, "LdrRegisterDllNotification"));
        auto unregisterFn = reinterpret_cast<LdrUnregisterDllNotificationFn>(
            GetProcAddress(ntdll, "LdrUnregisterDllNotification"));
        if (!registerFn || !unregisterFn)
            return false;

        m_targetName = targetDllName;
        m_targetLength = targetDllNameLength;
        m_onLoaded = onLoaded;
        m_context = context;
        m_unregisterFn = unregisterFn;
        m_stopping.store(false, std::memory_order_release);
        m_triggered.store(false, std::memory_order_release);

        m_work = CreateThreadpoolWork(&WorkCallback, this, nullptr);
        if (!m_work)
            return false;

        PVOID cookie = nullptr;
        if (registerFn(0, &DllNotificationCallback, this, &cookie) < 0 || !cookie)
        {
            CloseThreadpoolWork(m_work);
            m_work = nullptr;
            return false;
        }

        m_cookie = cookie;

        // Close the TOCTOU window if the target DLL finished loading before registration completed.
        HMODULE module = nullptr;
        if (GetModuleHandleExW(0, m_targetName, &module) && module)
        {
            if (m_cookie && m_unregisterFn)
            {
                m_unregisterFn(m_cookie);
                m_cookie = nullptr;
            }
            if (!m_triggered.exchange(true, std::memory_order_acq_rel))
                m_onLoaded(module, m_context);
            else
                FreeLibrary(module);
        }

        return true;
    }

    void UnregisterAndDrain()
    {
        m_stopping.store(true, std::memory_order_release);

        if (m_cookie && m_unregisterFn)
        {
            m_unregisterFn(m_cookie);
            m_cookie = nullptr;
        }

        if (m_work)
        {
            WaitForThreadpoolWorkCallbacks(m_work, TRUE);
            CloseThreadpoolWork(m_work);
            m_work = nullptr;
        }
    }

private:
    static wchar_t AsciiLower(wchar_t c)
    {
        return (c >= L'A' && c <= L'Z') ? static_cast<wchar_t>(c + (L'a' - L'A')) : c;
    }

    bool MatchesTarget(const LdrUnicodeString* baseDllName) const
    {
        if (!baseDllName || !baseDllName->Buffer)
            return false;

        if (baseDllName->Length != m_targetLength * sizeof(wchar_t))
            return false;

        for (size_t i = 0; i < m_targetLength; ++i)
        {
            if (AsciiLower(baseDllName->Buffer[i]) != AsciiLower(m_targetName[i]))
                return false;
        }

        return true;
    }

    // Executes under the OS loader lock: never call MinHook, LoadLibrary, or allocate here.
    static VOID CALLBACK DllNotificationCallback(
        ULONG notificationReason,
        const LdrDllNotificationData* notificationData,
        PVOID context)
    {
        if (notificationReason != kLdrDllNotificationReasonLoaded || !notificationData || !context)
            return;

        auto* self = static_cast<LazyDllNotifier*>(context);
        if (self->m_stopping.load(std::memory_order_acquire) ||
            self->m_triggered.load(std::memory_order_acquire))
        {
            return;
        }

        if (!self->MatchesTarget(notificationData->Loaded.BaseDllName))
            return;

        if (!self->m_triggered.exchange(true, std::memory_order_acq_rel))
            SubmitThreadpoolWork(self->m_work);
    }

    static VOID CALLBACK WorkCallback(PTP_CALLBACK_INSTANCE, PVOID context, PTP_WORK)
    {
        auto* self = static_cast<LazyDllNotifier*>(context);
        if (self->m_stopping.load(std::memory_order_acquire))
            return;

        HMODULE module = nullptr;
        if (!GetModuleHandleExW(0, self->m_targetName, &module) || !module)
        {
            self->m_triggered.store(false, std::memory_order_release);
            return;
        }

        if (self->m_stopping.load(std::memory_order_acquire))
        {
            FreeLibrary(module);
            return;
        }

        self->m_onLoaded(module, self->m_context);
    }

    const wchar_t* m_targetName = nullptr;
    size_t m_targetLength = 0;
    OnLoadedFn m_onLoaded = nullptr;
    void* m_context = nullptr;
    LdrUnregisterDllNotificationFn m_unregisterFn = nullptr;
    PVOID m_cookie = nullptr;
    PTP_WORK m_work = nullptr;
    std::atomic<bool> m_stopping{ false };
    std::atomic<bool> m_triggered{ false };
};

} // namespace Rebound
