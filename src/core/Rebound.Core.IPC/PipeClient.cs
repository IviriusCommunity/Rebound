// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using System.IO.Pipes;
using System.Security.Principal;
using System.Text;

namespace Rebound.Core.IPC;

public sealed class ClientMessageReceivedEventArgs(string message) : EventArgs
{
    public string Message { get; } = message;
}

public interface IPipeClient
{
    event EventHandler<ClientMessageReceivedEventArgs>? MessageReceived;
    Task ConnectAsync();
    Task SendAsync(string message);
    void StopClient();
}

/// <summary>A reconnectable pipe client with serialized connection and write operations.</summary>
public sealed class PipeClient(string pipeName) : IPipeClient, IDisposable
{
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private NamedPipeClientStream? _pipe;
    private bool _disposed;

    public event EventHandler<ClientMessageReceivedEventArgs>? MessageReceived;

    public async Task ConnectAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _connectLock.WaitAsync(_stop.Token).ConfigureAwait(false);
        try
        {
            if (_pipe?.IsConnected == true) return;
            var candidate = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            try
            {
                await candidate.ConnectAsync(250, _stop.Token).ConfigureAwait(false);
            }
            catch
            {
                await candidate.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            var previous = Interlocked.Exchange(ref _pipe, candidate);
            if (previous is not null) await previous.DisposeAsync().ConfigureAwait(false);
            _ = ReadLoopAsync(candidate);
        }
        finally { _connectLock.Release(); }
    }

    private async Task ReadLoopAsync(NamedPipeClientStream pipe)
    {
        using var reader = new StreamReader(pipe, new UTF8Encoding(false, true), false, 4096, leaveOpen: true);
        var buffer = new char[4096];
        var message = new StringBuilder();
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                int count = await reader.ReadAsync(buffer.AsMemory(), _stop.Token).ConfigureAwait(false);
                if (count == 0) break;
                for (int i = 0; i < count; i++)
                {
                    if (buffer[i] == '\n')
                    {
                        string value = message.ToString();
                        message.Clear();
                        try { MessageReceived?.Invoke(this, new(value)); }
                        catch (Exception) { /* Subscriber failures must not stop the reader. */ }
                    }
                    else
                    {
                        if (message.Length >= 65536) return;
                        message.Append(buffer[i]);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or DecoderFallbackException)
        {
            // A later ConnectAsync opens a new stream. Never clear a newer connection.
        }
        finally
        {
            Interlocked.CompareExchange(ref _pipe, null, pipe);
            await pipe.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async Task SendAsync(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var payload = Encoding.UTF8.GetBytes(message + "\n");
        await _sendLock.WaitAsync(_stop.Token).ConfigureAwait(false);
        try
        {
            var pipe = _pipe ?? throw new InvalidOperationException("Pipe not connected.");
            await pipe.WriteAsync(payload.AsMemory(), _stop.Token).ConfigureAwait(false);
            await pipe.FlushAsync(_stop.Token).ConfigureAwait(false);
        }
        finally { _sendLock.Release(); }
    }

    public void StopClient()
    {
        if (_disposed) return;
        _stop.Cancel();
        Interlocked.Exchange(ref _pipe, null)?.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        StopClient();
        _disposed = true;
        _connectLock.Dispose();
        _sendLock.Dispose();
        _stop.Dispose();
    }
}
