// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using Rebound.Core.Native.Windows;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Rebound.Core.SystemInformation.Hardware;

public static class GPU
{
    private static readonly Lock _usageLock = new();
    private static long _lastQueryTick;
    private static int _lastUsage;

    /// <returns>
    /// The current GPU usage, in percentage.
    /// </returns>
    public static unsafe int GetUsage()
    {
        lock (_usageLock)
        {
            var now = Environment.TickCount64;
            if (_lastQueryTick != 0 && now - _lastQueryTick < 900)
                return _lastUsage;

            double maxUsage = 0;

            if (WmiConnection.Shared.ExecuteWmiQuery(
                "SELECT UtilizationPercentage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine WHERE Name LIKE '%engtype_3D%'",
                ptr =>
                {
                    var usage = WmiConnection.GetDouble((IWbemClassObject*)ptr, "UtilizationPercentage");
                    if (usage > maxUsage) maxUsage = usage;
                }))
            {
                _lastUsage = (int)Math.Clamp(maxUsage, 0, 100);
            }

            _lastQueryTick = Environment.TickCount64;
            return _lastUsage;
        }
    }

    /// <summary>
    /// Queries the current GPU name via DXGI.
    /// </summary>
    /// <returns>
    /// The current GPU name. If none, Unknown.
    /// </returns>
    public static unsafe string GetName()
    {
        using ComPtr<IDXGIFactory> factory = default;
        using ComPtr<IDXGIAdapter> adapter = default;
        var iid = IID.IID_IDXGIFactory;

        if (FAILED(DirectX.CreateDXGIFactory(&iid, (void**)factory.GetAddressOf())) || factory.Get() == null)
            return "Unknown";

        if (FAILED(factory.Get()->EnumAdapters(0, adapter.GetAddressOf())) || adapter.Get() == null)
            return "Unknown";

        DXGI_ADAPTER_DESC desc = default;
        if (FAILED(adapter.Get()->GetDesc(&desc)))
            return "Unknown";

        var descSpan = new ReadOnlySpan<char>(&desc.Description.e0, 128);
        var nullIndex = descSpan.IndexOf('\0');
        var rawName = nullIndex >= 0 ? new string(descSpan[..nullIndex]) : new string(descSpan);
        var normalized = Normalizer.NormalizeTrademarkSymbols(rawName);
        return string.IsNullOrWhiteSpace(normalized) ? "Unknown" : normalized;
    }
}