// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using Windows.Win32;
using Windows.Win32.System.Performance;
using static TerraFX.Interop.Windows.Windows;

#pragma warning disable CA1031 // Do not catch general exception types

namespace Rebound.Core.SystemInformation.Hardware;

public static class GPU
{
    private const string GpuEngineCounterPath = @"\GPU Engine(*)\Utilization Percentage";
    private const uint PdhErrorSuccess = 0x00000000u;
    private const uint PdhCStatusValidData = 0x00000000u;
    private const uint PdhCStatusNewData = 0x00000001u;
    private const uint PdhMoreData = 0x800007D2u;
    private const uint PdhNoData = 0x800007D5u;
    private const uint PdhCalcNegativeDenominator = 0x800007D6u;
    private const uint PdhCalcNegativeValue = 0x800007D8u;
    private const uint PdhInvalidData = 0xC0000BC6u;
    private const uint MaxPdhBufferBytes = 16 * 1024 * 1024;

    private static readonly Lock _usageLock = new();
    private static PDH_HQUERY _pdhQuery;
    private static PDH_HCOUNTER _pdhCounter;
    private static byte[]? _pdhBuffer;
    private static long _lastQueryTick;
    private static int _lastUsage;

    private static void ResetPdhQuery()
    {
        if (_pdhQuery != default)
        {
            try
            {
                _ = PInvoke.PdhCloseQuery(_pdhQuery);
            }
            catch
            {
            }

            _pdhQuery = default;
            _pdhCounter = default;
        }
    }

    private static unsafe bool EnsurePdhQueryReadyLocked()
    {
        if (_pdhQuery != default && _pdhCounter != default)
            return true;

        ResetPdhQuery();

        PDH_HQUERY query;
        if (PInvoke.PdhOpenQuery(new global::Windows.Win32.Foundation.PCWSTR(null), 0, &query) != PdhErrorSuccess || query == default)
            return false;

        PDH_HCOUNTER counter;
        uint addStatus;
        fixed (char* pPath = GpuEngineCounterPath)
        {
            addStatus = PInvoke.PdhAddEnglishCounter(query, new global::Windows.Win32.Foundation.PCWSTR(pPath), 0, &counter);
        }

        if (addStatus != PdhErrorSuccess || counter == default)
        {
            _ = PInvoke.PdhCloseQuery(query);
            return false;
        }

        // PDH rate counters require a priming collection before formatted values can be read.
        if (PInvoke.PdhCollectQueryData(query) != PdhErrorSuccess)
        {
            _ = PInvoke.PdhCloseQuery(query);
            return false;
        }

        _pdhQuery = query;
        _pdhCounter = counter;
        return false;
    }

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

            try
            {
                if (!EnsurePdhQueryReadyLocked())
                {
                    _lastUsage = 0;
                    _lastQueryTick = Environment.TickCount64;
                    return 0;
                }

                if (PInvoke.PdhCollectQueryData(_pdhQuery) != PdhErrorSuccess)
                {
                    ResetPdhQuery();
                    _lastUsage = 0;
                    _lastQueryTick = Environment.TickCount64;
                    return 0;
                }

                double sum = 0.0;
                bool succeeded = false;
                uint lastStatus = PdhErrorSuccess;

                for (int attempt = 0; attempt < 3; attempt++)
                {
                    uint bufferSize = _pdhBuffer is null ? 0u : (uint)_pdhBuffer.Length;
                    uint itemCount = 0;
                    uint status;

                    fixed (byte* pBuf = _pdhBuffer)
                    {
                        status = PInvoke.PdhGetFormattedCounterArray(
                            _pdhCounter,
                            PDH_FMT.PDH_FMT_DOUBLE,
                            &bufferSize,
                            &itemCount,
                            (PDH_FMT_COUNTERVALUE_ITEM_W*)pBuf);
                        lastStatus = status;

                        if (status == PdhErrorSuccess)
                        {
                            if (pBuf != null &&
                                itemCount > 0 &&
                                (ulong)itemCount * (ulong)sizeof(PDH_FMT_COUNTERVALUE_ITEM_W) <= (ulong)_pdhBuffer!.Length)
                            {
                                var items = (PDH_FMT_COUNTERVALUE_ITEM_W*)pBuf;
                                byte* bufEnd = pBuf + _pdhBuffer.Length;
                                for (uint i = 0; i < itemCount; i++)
                                {
                                    if (!Is3DEngineInstance((nint)items[i].szName.Value, pBuf, bufEnd))
                                        continue;

                                    var value = items[i].FmtValue;
                                    if (value.CStatus is PdhCStatusValidData or PdhCStatusNewData)
                                    {
                                        var usage = value.doubleValue;
                                        if (double.IsFinite(usage) && usage > 0.0)
                                            sum += usage;
                                    }
                                }
                            }

                            succeeded = true;
                            break;
                        }
                    }

                    if (status != PdhMoreData || bufferSize == 0 || bufferSize > MaxPdhBufferBytes)
                        break;

                    uint allocSize = bufferSize <= MaxPdhBufferBytes - 1024 ? bufferSize + 1024 : MaxPdhBufferBytes;
                    _pdhBuffer = new byte[allocSize];
                }

                if (!succeeded)
                {
                    if (lastStatus is not (PdhNoData or PdhInvalidData or PdhCalcNegativeDenominator or PdhCalcNegativeValue))
                        ResetPdhQuery();
                    _lastUsage = 0;
                }
                else
                {
                    _lastUsage = (int)Math.Clamp(sum, 0.0, 100.0);
                }
            }
            catch
            {
                ResetPdhQuery();
                _lastUsage = 0;
            }

            _lastQueryTick = Environment.TickCount64;
            return _lastUsage;
        }
    }

    private static unsafe bool Is3DEngineInstance(nint szName, byte* bufStart, byte* bufEnd)
    {
        byte* namePtr = (byte*)szName;
        if (namePtr < bufStart || namePtr >= bufEnd)
            return false;

        int maxChars = (int)((bufEnd - namePtr) / sizeof(char));
        if (maxChars <= 0)
            return false;

        var rawSpan = new ReadOnlySpan<char>(namePtr, maxChars);
        int nulIndex = rawSpan.IndexOf('\0');
        var nameSpan = nulIndex >= 0 ? rawSpan[..nulIndex] : rawSpan;
        return nameSpan.Contains("engtype_3D", StringComparison.OrdinalIgnoreCase);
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