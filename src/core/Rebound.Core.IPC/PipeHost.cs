// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

#pragma warning disable CA1031 // Do not catch general exception types

namespace Rebound.Core.IPC;

public sealed class HostMessageReceivedEventArgs(string message) : EventArgs
{
    public string Message { get; } = message;
}

public interface IPipeHost
{
    event EventHandler<HostMessageReceivedEventArgs>? MessageReceived;

    Task StartAsync();

    void StopHost();

    void Broadcast(string message);
}

/// <summary>
/// Initializes a new instance of the PipeHost class with the specified pipe name and access level.
/// </summary>
/// <param name="pipeName">The name of the pipe to host. This value cannot be null.</param>
/// <param name="accessLevel">The access level that determines which clients are permitted to connect. Defaults to ModWhitelist if not
/// specified.</param>
/// <exception cref="ArgumentNullException">Thrown if <paramref name="pipeName"/> is null.</exception>
public sealed class PipeHost(string pipeName, AccessLevel accessLevel = AccessLevel.ModWhitelist) : IPipeHost, IDisposable
{
    private readonly string _pipeName = pipeName ?? throw new ArgumentNullException(nameof(pipeName));
    private readonly AccessLevel _accessLevel = accessLevel;
    private readonly ConcurrentDictionary<string, PipeConnection> _connections = new();
    private readonly ConcurrentDictionary<NamedPipeServerStream, byte> _listeners = new();
    private readonly ThreadSafePathCollection _whitelistedPaths = new();
    private const int MaxMessageLength = 64 * 1024;
    private volatile bool _running;
    private int _connectionCounter;

    /// <summary>
    /// Occurs when a message is received from the pipe connection.
    /// </summary>
    /// <remarks>The event provides the associated <see cref="PipeConnection"/> and the received message as a
    /// string. Subscribers can use this event to process incoming messages in real time. This event is typically raised
    /// on the thread that receives the message; ensure thread safety when handling the event if accessing shared
    /// resources.</remarks>
    public event EventHandler<HostMessageReceivedEventArgs>? MessageReceived;

    /// <summary>
    /// Gets the collection of file system paths that are permitted for access or operations.
    /// </summary>
    /// <remarks>The returned list contains absolute paths that are considered safe or allowed by
    /// the application. Modifying the contents of this list affects which paths are treated as whitelisted. This
    /// property is read-only; to change the set of whitelisted paths, modify the list directly.</remarks>
    public Collection<string> WhitelistedPaths => _whitelistedPaths;

    private sealed class ThreadSafePathCollection : Collection<string>
    {
        private readonly Lock _gate = new();

        public string[] Snapshot()
        {
            lock (_gate)
            {
                var copy = new string[Count];
                CopyTo(copy, 0);
                return copy;
            }
        }

        protected override void InsertItem(int index, string item)
        {
            lock (_gate) base.InsertItem(index, item);
        }

        protected override void SetItem(int index, string item)
        {
            lock (_gate) base.SetItem(index, item);
        }

        protected override void RemoveItem(int index)
        {
            lock (_gate) base.RemoveItem(index);
        }

        protected override void ClearItems()
        {
            lock (_gate) base.ClearItems();
        }
    }

    /// <summary>
    /// Starts the host asynchronously, enabling it to begin accepting incoming connections.
    /// </summary>
    /// <remarks>This method should be called only once during the host's lifecycle. Subsequent calls will
    /// result in an exception. The host will begin accepting connections immediately after this method
    /// completes.</remarks>
    /// <returns>A task that represents the asynchronous start operation. The task completes when the host has started accepting
    /// connections.</returns>
    /// <exception cref="InvalidOperationException">Thrown if the host is already running.</exception>
    public async Task StartAsync()
    {
        if (_running) throw new InvalidOperationException("Host already started");
        _running = true;
        await AcceptLoopAsync().ConfigureAwait(true);
    }

    /// <summary>
    /// Stops the current operation and releases all associated resources.
    /// </summary>
    /// <remarks>After calling this method, the instance will no longer process events or notify listeners.
    /// This method disposes all registered listeners and suppresses any exceptions thrown during disposal. It is safe
    /// to call this method multiple times; subsequent calls have no effect.</remarks>
    public void StopHost()
    {
        _running = false;
        foreach (var listener in _listeners.Keys)
        {
            try
            {
                listener.Dispose();
            }
            catch { }
        }
    }

    /// <summary>
    /// Continuously accepts incoming client connections on the named pipe server while the server is running.
    /// </summary>
    /// <remarks>This method listens for new client connections and initiates handling for each client in a
    /// separate asynchronous operation. An ownership or listener failure stops the host;
    /// the host never joins a pipe owned by another server.</remarks>
    /// <returns>A task that represents the asynchronous accept loop operation.</returns>
    private async Task AcceptLoopAsync()
    {
        var pipeSecurity = CreatePipeSecurity();
        NamedPipeServerStream? pending = null;
        NamedPipeServerStream CreateListener(bool first)
        {
            var listener = NamedPipeServerStreamAcl.Create(
                _pipeName, PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Message,
                PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None),
                0, 0, pipeSecurity);
            _listeners.TryAdd(listener, 0);
            return listener;
        }

        try
        {
            pending = CreateListener(true);
            while (_running)
            {
                if (pending is null)
                {
                    try
                    {
                        pending = CreateListener(false);
                    }
                    catch (IOException) when (_running)
                    {
                        await Task.Delay(250).ConfigureAwait(false);
                        continue;
                    }
                }

                await pending.WaitForConnectionAsync().ConfigureAwait(false);
                if (!_running)
                    break;

                // Keep an owned listener alive before the connected stream can be
                // rejected/disposed. Otherwise an idle gap permits pipe squatting.
                var connected = pending;
                pending = null;
                try
                {
                    pending = CreateListener(false);
                }
                catch (IOException) when (_running)
                {
                    // At the OS 255-instance ceiling; existing instances keep the pipe owned until one closes.
                }
                _ = HandleClientAsync(connected);
            }
        }
        catch (Exception ex) when (!_running && ex is IOException or ObjectDisposedException)
        {
            // StopHost closed the pending listener.
        }
        finally
        {
            _running = false;
            if (pending is not null)
            {
                _listeners.TryRemove(pending, out _);
                await pending.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Allows only local processes belonging to this user. Everyone means any
    /// executable in this user's session, never other users or remote clients.
    /// </summary>
    private static PipeSecurity CreatePipeSecurity()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new InvalidOperationException("Current user SID unavailable.");
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        // PipeDirection.InOut maps GENERIC_WRITE to include CreateNewInstance; ownership is enforced by FirstPipeInstance.
        security.AddAccessRule(new PipeAccessRule(
            user,
            PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance,
            AccessControlType.Allow));
        return security;
    }

    /// <summary>
    /// Handles an incoming client connection on the specified named pipe server asynchronously, performing access
    /// checks and managing the connection lifecycle.
    /// </summary>
    /// <remarks>This method enforces access control based on the configured access level and tracks active
    /// connections. It reads messages from the client and invokes the MessageReceived event for each complete message.
    /// The connection is automatically removed and disposed when the client disconnects or an error occurs.</remarks>
    /// <param name="server">The named pipe server stream representing the client connection to handle. Must be connected before calling this
    /// method.</param>
    /// <returns>A task that represents the asynchronous operation of handling the client connection. The task completes when the
    /// connection is closed or disposed.</returns>
    private async Task HandleClientAsync(NamedPipeServerStream server)
    {
        PipeConnection? connection = null;
        try
        {
            connection = PipeConnection.TryCreate(server, _accessLevel);
            if (connection is null || !IsClientAllowed(connection))
            {
                Debug.WriteLine($"[PipeHost] Rejected client on '{_pipeName}'.");
                connection?.Dispose();
                _listeners.TryRemove(server, out _);
                await server.DisposeAsync().ConfigureAwait(false);
                return;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[PipeHost] Client identification failed: {ex.Message}");
            connection?.Dispose();
            _listeners.TryRemove(server, out _);
            await server.DisposeAsync().ConfigureAwait(false);
            return;
        }

        var key = $"{connection.ProcessId}_{Interlocked.Increment(ref _connectionCounter)}";
        bool registered = false;
        if (connection.IsUserVerified)
        {
            if (!_connections.TryAdd(key, connection))
            {
                _listeners.TryRemove(server, out _);
                connection.Dispose();
                return;
            }
            registered = true;
        }

        try
        {
            var buffer = new byte[4096];
            var utf8 = new UTF8Encoding(false, true);
            using var messageBytes = new MemoryStream();

            while (_running && server.IsConnected)
            {
                int n = await server.ReadAsync(buffer.AsMemory()).ConfigureAwait(false);

                if (n == 0)
                    break;

                if (!connection.IsUserVerified)
                {
                    if (!connection.VerifyDeferredUser())
                    {
                        Debug.WriteLine($"[PipeHost] Rejected unverified elevated client on '{_pipeName}'.");
                        return;
                    }

                    if (!registered)
                    {
                        if (!_connections.TryAdd(key, connection))
                            return;
                        registered = true;
                    }
                }

                for (int i = 0; i < n; i++)
                {
                    byte b = buffer[i];

                    if (b == (byte)'\n')
                    {
                        string message;
                        try
                        {
                            message = utf8.GetString(messageBytes.GetBuffer(), 0, (int)messageBytes.Length);
                        }
                        catch (DecoderFallbackException)
                        {
                            return;
                        }
                        messageBytes.SetLength(0);

                        try
                        {
                            MessageReceived?.Invoke(connection, new(message));
                        }
                        catch { }
                    }
                    else
                    {
                        if (messageBytes.Length >= MaxMessageLength)
                            return;
                        messageBytes.WriteByte(b);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Client disconnected or host stopped.
        }
        finally
        {
            if (registered)
                _connections.TryRemove(key, out _);
            _listeners.TryRemove(server, out _);
            connection.Dispose();
        }
    }

    private bool IsClientAllowed(PipeConnection connection) => _accessLevel switch
    {
        AccessLevel.Everyone => true, // User and session were checked by TryCreate or deferred to first read.
        AccessLevel.CurrentProcess => connection.ProcessId == Environment.ProcessId,
        AccessLevel.ModWhitelist => connection.ExecutablePath is not null &&
            _whitelistedPaths.Snapshot().Any(path => Path.IsPathFullyQualified(path) &&
                string.Equals(Path.GetFullPath(path), connection.ExecutablePath,
                    StringComparison.OrdinalIgnoreCase)),
        _ => false
    };

    /// <summary>
    /// Sends the specified message to all active connections.
    /// </summary>
    /// <remarks>If an error occurs while sending the message to a connection, the error is silently ignored
    /// and broadcasting continues for other connections.</remarks>
    /// <param name="message">The message to broadcast to all connected clients. Cannot be null.</param>
    public void Broadcast(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.Contains('\n', StringComparison.Ordinal))
            throw new ArgumentException("IPC messages cannot contain newline characters.", nameof(message));

        var entries = _connections.ToArray();
        if (entries.Length == 0) return;

        var tasks = new List<Task>(entries.Length);
        foreach (var kvp in entries)
        {
            if (!kvp.Value.IsUserVerified)
                continue;
            tasks.Add(SendBroadcastEntryAsync(kvp.Key, kvp.Value, message));
        }

        if (tasks.Count == 0) return;

        try
        {
            Task.WhenAll(tasks).Wait(TimeSpan.FromMilliseconds(1500));
        }
        catch { }
    }

    private async Task SendBroadcastEntryAsync(string key, PipeConnection connection, string message)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1000));
        try
        {
            await connection.WriteMessageAsync(message, cts.Token).ConfigureAwait(false);
        }
        catch
        {
            if (_connections.TryRemove(key, out var removed))
            {
                _listeners.TryRemove(removed.Stream, out _);
                removed.Dispose();
            }
        }
    }

    /// <summary>
    /// Releases all resources used by the instance and its managed connections.
    /// </summary>
    /// <remarks>Call this method when you are finished using the instance to ensure that all associated
    /// connections are properly disposed and internal resources are freed. After calling <see cref="Dispose"/>, the
    /// instance should not be used further.</remarks>
    public void Dispose()
    {
        StopHost();
        foreach (var kvp in _connections)
        {
            kvp.Value.Dispose();
        }
        _connections.Clear();
    }
}
