// Copyright (C) Ivirius(TM) Community 2020 - 2025. All Rights Reserved.
// Licensed under the MIT License.

using Rebound.Core.SystemInformation.Software;

#pragma warning disable CA1031 // Do not catch general exception types

namespace Rebound.Core.SystemInformation.Hardware;

public partial class HardwareFeedUpdateEventArgs(int cpuUsage, int ramUsageBytes, int ramUsagePercent, int gpuUsage, TimeSpan uptime) : EventArgs
{
    public int CpuUsage { get; set; } = cpuUsage;
    public int RamUsageBytes { get; set; } = ramUsageBytes;
    public int RamUsagePercent { get; set; } = ramUsagePercent;
    public int GpuUsage { get; set; } = gpuUsage;
    public TimeSpan Uptime { get; set; } = uptime;
}

/// <summary>
/// Monitors hardware usage in real time and returns values for CPU, GPU, and RAM by checking every <see cref="POLLING_INTERVAL"/> miliseconds.
/// Subscribe to the <see cref="OnUpdate"/> event to retrieve the updated values.
/// This service is to be used on a background thread.
/// </summary>
public partial class LiveHardwareFeed : IDisposable
{
    /// <summary>
    /// Sends the current hardware usage numbers.
    /// </summary>
    public event EventHandler<HardwareFeedUpdateEventArgs>? OnUpdate;

    public int CpuUsage { get; private set; }
    public int RamUsageBytes { get; private set; }
    public int RamUsagePercent { get; private set; }
    public int GpuUsage { get; private set; }
    public TimeSpan Uptime { get; private set; }

    /// <summary>
    /// <see langword="true"/> if the service is running. Otherwise <see langword="false"/>.
    /// </summary>
    public bool IsRunning { get; private set; }

    private readonly Lock _stateLock = new();
    private bool _disposed;
    private PeriodicTimer? _timer;
    private CancellationTokenSource? _cts;

    private const int POLLING_INTERVAL = 1000;

    public void Start()
    {
        PeriodicTimer timer;
        CancellationToken token;

        lock (_stateLock)
        {
            if (IsRunning || _disposed) return;

            _cts = new CancellationTokenSource();
            _timer = new PeriodicTimer(TimeSpan.FromMilliseconds(POLLING_INTERVAL));
            IsRunning = true;
            timer = _timer;
            token = _cts.Token;
        }

        _ = Task.Run(() => RunLoopAsync(timer, token));
    }

    public void Stop()
    {
        PeriodicTimer? timer;
        CancellationTokenSource? cts;

        lock (_stateLock)
        {
            if (!IsRunning && _timer is null && _cts is null) return;

            IsRunning = false;
            timer = _timer;
            _timer = null;
            cts = _cts;
            _cts = null;
        }

        DisposeResources(timer, cts);
    }

    private static void DisposeResources(PeriodicTimer? timer, CancellationTokenSource? cts)
    {
        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        timer?.Dispose();
        cts?.Dispose();
    }

    private async Task RunLoopAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                if (ct.IsCancellationRequested)
                    break;

                Tick(ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void Tick(CancellationToken ct)
    {
        try
        {
            CpuUsage = CPU.GetUsage();
            RAM.GetUsageSnapshot(out var ramPercent, out var ramMegabytes);
            RamUsagePercent = ramPercent;
            RamUsageBytes = ramMegabytes;
            GpuUsage = GPU.GetUsage();
            Uptime = WindowsInformation.GetUptime();

            if (!ct.IsCancellationRequested)
            {
                OnUpdate?.Invoke(this, new HardwareFeedUpdateEventArgs(CpuUsage, RamUsageBytes, RamUsagePercent, GpuUsage, Uptime));
            }
        }
        catch
        {
        }
    }

    protected virtual void Dispose(bool disposing)
    {
        PeriodicTimer? timer = null;
        CancellationTokenSource? cts = null;

        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;

            if (disposing)
            {
                IsRunning = false;
                timer = _timer;
                _timer = null;
                cts = _cts;
                _cts = null;
            }
        }

        if (disposing)
        {
            DisposeResources(timer, cts);
        }
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    ~LiveHardwareFeed() => Dispose(false);
}