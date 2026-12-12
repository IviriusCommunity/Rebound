// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Windows.Win32;
using Windows.Win32.System.Threading;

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
    private const int ConnectTimeoutMs = 2000;
    private const int ErrorAccessDenied = 5;

    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private NamedPipeClientStream? _pipe;
    private int _disposed;

    public event EventHandler<ClientMessageReceivedEventArgs>? MessageReceived;
    public event EventHandler? Disconnected;

    public async Task ConnectAsync()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        CancellationToken token;
        try { token = _stop.Token; }
        catch (ObjectDisposedException) { throw new ObjectDisposedException(nameof(PipeClient)); }

        await _connectLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_pipe?.IsConnected == true) return;
            var candidate = new NamedPipeClientStream(".", pipeName, PipeAccessRights.ReadWrite,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None);
            try
            {
                await candidate.ConnectAsync(ConnectTimeoutMs, token).ConfigureAwait(false);
                if (!VerifyServerProcess(candidate))
                    throw new UnauthorizedAccessException("Pipe server identity verification failed.");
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
        finally
        {
            try { _connectLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private static bool VerifyServerProcess(NamedPipeClientStream pipe)
    {
        if (!PInvoke.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint serverPid) ||
            serverPid == 0 ||
            !PInvoke.GetNamedPipeServerSessionId(pipe.SafePipeHandle, out uint serverSession))
            return false;

        using var currentProcess = Process.GetCurrentProcess();
        if (serverSession != (uint)currentProcess.SessionId)
            return false;

        using var serverProcess = PInvoke.OpenProcess_SafeHandle(
            PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION, false, serverPid);
        if (serverProcess.IsInvalid)
            return Marshal.GetLastPInvokeError() == ErrorAccessDenied;

        try
        {
            using var serverToken = PipePeer.OpenToken(serverProcess, PipePeer.TokenQuery);
            using var serverIdentity = new WindowsIdentity(serverToken.DangerousGetHandle());
            using var currentIdentity = WindowsIdentity.GetCurrent();
            return serverIdentity.User is not null && serverIdentity.User == currentIdentity.User;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorAccessDenied)
        {
            // Medium-integrity clients cannot open tokens of elevated or SYSTEM servers in the same session.
            return true;
        }
    }

    private async Task ReadLoopAsync(NamedPipeClientStream pipe)
    {
        using var reader = new StreamReader(pipe, new UTF8Encoding(false, true), false, 4096, leaveOpen: true);
        var buffer = new char[4096];
        var message = new StringBuilder();
        try
        {
            var token = _stop.Token;
            while (!token.IsCancellationRequested)
            {
                int count = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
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
            bool wasActive = ReferenceEquals(Interlocked.CompareExchange(ref _pipe, null, pipe), pipe);
            await pipe.DisposeAsync().ConfigureAwait(false);
            if (wasActive)
            {
                try { Disconnected?.Invoke(this, EventArgs.Empty); }
                catch (Exception) { }
            }
        }
    }

    public async Task SendAsync(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.Contains('\n', StringComparison.Ordinal))
            throw new ArgumentException("IPC messages cannot contain newline characters.", nameof(message));
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        CancellationToken token;
        try { token = _stop.Token; }
        catch (ObjectDisposedException) { throw new ObjectDisposedException(nameof(PipeClient)); }

        var payload = Encoding.UTF8.GetBytes(message + "\n");
        await _sendLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var pipe = _pipe ?? throw new InvalidOperationException("Pipe not connected.");
            await pipe.WriteAsync(payload.AsMemory(), token).ConfigureAwait(false);
            await pipe.FlushAsync(token).ConfigureAwait(false);
        }
        finally
        {
            try { _sendLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    public void StopClient()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try { _stop.Cancel(); } catch (ObjectDisposedException) { }
        Interlocked.Exchange(ref _pipe, null)?.Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _stop.Cancel(); } catch (ObjectDisposedException) { }
        Interlocked.Exchange(ref _pipe, null)?.Dispose();
        _connectLock.Dispose();
        _sendLock.Dispose();
        _stop.Dispose();
    }
}
