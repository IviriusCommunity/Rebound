// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using Microsoft.Win32;
using Rebound.Core.Native.TerraFX;
using System.Runtime.InteropServices;
using static TerraFX.Interop.Windows.Windows;
using FILETIME = TerraFX.Interop.Windows.FILETIME;

namespace Rebound.Core.SystemInformation.Hardware;

public static class CPU
{
    private static readonly Lock _lock = new();
    private static bool _firstCpuRead = true;
    private static FILETIME _prevIdleTime, _prevKernelTime, _prevUserTime;

    /// <summary>
    /// Retrieves the CPU architecture of the current process using RuntimeInformation.ProcessArchitecture 
    /// and maps it to a human-readable string.
    /// </summary>
    /// <returns>
    /// A string representing the CPU architecture of the current process. Possible values include "x64", "x86",
    /// "ARM64", "ARM", "WASM", "S390x", "LoongArch64", "ARMv6", "PPC64LE", or "Unknown" if the architecture cannot be determined.
    /// </returns>
#pragma warning disable CA1024 // Use properties where appropriate
    public static string GetArchitecture() => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => "x64",
        Architecture.X86 => "x86",
        Architecture.Arm64 => "ARM64",
        Architecture.Arm => "ARM",
        Architecture.Wasm => "WASM",
        Architecture.S390x => "S390x",
        Architecture.LoongArch64 => "LoongArch64",
        Architecture.Armv6 => "ARMv6",
        Architecture.Ppc64le => "PPC64LE",
        _ => "Unknown"
    };
#pragma warning restore CA1024 // Use properties where appropriate

    /// <returns>
    /// The current CPU usage, in percentage.
    /// </returns>
    public static unsafe int GetUsage()
    {
        FILETIME idle, kernel, user;
        if (!GetSystemTimes(&idle, &kernel, &user)) return 0;

        lock (_lock)
        {
            if (_firstCpuRead)
            {
                (_prevIdleTime, _prevKernelTime, _prevUserTime) = (idle, kernel, user);
                _firstCpuRead = false;
                return 0;
            }

            long idleDiff = idle.ToLong() - _prevIdleTime.ToLong();
            long kernelDiff = kernel.ToLong() - _prevKernelTime.ToLong();
            long userDiff = user.ToLong() - _prevUserTime.ToLong();

            (_prevIdleTime, _prevKernelTime, _prevUserTime) = (idle, kernel, user);

            if (idleDiff < 0 || kernelDiff < 0 || userDiff < 0)
                return 0;

            ulong idleDelta = (ulong)idleDiff;
            ulong total = (ulong)kernelDiff + (ulong)userDiff;

            if (total == 0 || idleDelta >= total)
                return 0;

            return Math.Clamp((int)((total - idleDelta) * 100 / total), 0, 100);
        }
    }

    /// <returns>
    /// The current CPU name. If none, Unknown.
    /// </returns>
    public static string GetName()
    {
        return Normalizer.NormalizeTrademarkSymbols((Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", "Unknown") ?? "Unknown").ToString()!) ?? "Unknown";
    }
}