// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using System.ComponentModel;
using System.IO.Pipes;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using System.Text;
using Windows.Win32;
using Windows.Win32.System.Threading;

#pragma warning disable CA1031 // Do not catch general exception types

namespace Rebound.Core.IPC;

public enum AccessLevel
{
    /// <summary>Only this exact process may connect.</summary>
    CurrentProcess,
    /// <summary>Only explicitly listed absolute executable paths may connect.</summary>
    ModWhitelist,
    /// <summary>Any executable belonging to the same local user and session.</summary>
    Everyone
}

public interface IPipeConnection
{
    string? ExecutablePath { get; }
    void WriteMessage(string message);
    string? ReadMessage();
}

public sealed class PipeConnection : IPipeConnection, IDisposable
{
    private const int MaxMessageLength = 64 * 1024;
    private const int ErrorAccessDenied = 5;
    private const int ErrorInsufficientBuffer = 122;

    internal NamedPipeServerStream Stream { get; }
    public int ProcessId { get; }
    private readonly SafeFileHandle? _clientProcess;
    private static readonly int[] ComparedTokenFields = [12, 20, 21, 26, 29];
    private static readonly int[] ComparedGroupFields = [2, 11, 30];

    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private int _disposed;
    private int _userVerified;

    internal bool IsUserVerified => Volatile.Read(ref _userVerified) != 0;

    /// <summary>
    /// Gets the full file system path to the executable associated with the current process.
    /// </summary>
    public string? ExecutablePath { get; }

    /// <summary>
    /// Initializes a new instance of the PipeConnection class using the specified named pipe stream, process
    /// identifier, and executable path.
    /// </summary>
    /// <param name="stream">The NamedPipeServerStream instance that provides the underlying pipe connection. Cannot be null.</param>
    /// <param name="pid">The process identifier (PID) associated with the connected client.</param>
    /// <param name="exePath">The file system path to the executable of the connected process, or null if not available.</param>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="stream"/> is null.</exception>
    internal PipeConnection(NamedPipeServerStream stream, int pid, string? exePath, SafeFileHandle? clientProcess, bool userVerified = true)
    {
        Stream = stream ?? throw new ArgumentNullException(nameof(stream));
        ProcessId = pid;
        ExecutablePath = exePath;
        _clientProcess = clientProcess;
        _userVerified = userVerified ? 1 : 0;
    }

    /// <summary>
    /// Verifies client user SID via pipe impersonation after the first read when OpenProcessToken
    /// returned ERROR_ACCESS_DENIED (for example, an elevated client connecting to a medium-integrity host).
    /// </summary>
    internal bool VerifyDeferredUser()
    {
        if (IsUserVerified) return true;
        SecurityIdentifier? currentUser;
        using (var current = WindowsIdentity.GetCurrent())
            currentUser = current.User;
        if (currentUser is null) return false;

        bool matched = false;
        try
        {
            Stream.RunAsClient(() =>
            {
                using var peer = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
                matched = peer.User is not null && peer.User == currentUser;
            });
        }
        catch
        {
            return false;
        }

        if (matched)
            Volatile.Write(ref _userVerified, 1);
        return matched;
    }

    /// <summary>
    /// Opens the connected process's primary token, without substituting the host's
    /// identity. The caller owns the returned handle. The process handle is retained
    /// for the connection lifetime so later requests cannot follow a reused PID.
    /// </summary>
    public SafeAccessTokenHandle OpenClientToken()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_clientProcess is null)
            throw new Win32Exception(ErrorAccessDenied);
        SafeAccessTokenHandle? token = PipePeer.OpenToken(_clientProcess, PipePeer.TokenQuery | PipePeer.TokenDuplicate);
        try
        {
            using var primaryIdentity = new WindowsIdentity(token.DangerousGetHandle());
            // Called only after a request was read. Bind the retained process token
            // to the actual pipe security context as well: a stale/reused PID or a
            // client impersonating a less privileged identity must never select a
            // more privileged primary token.
            Stream.RunAsClient(() =>
            {
                using var peer = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
                if (peer.ImpersonationLevel < TokenImpersonationLevel.Identification ||
                    peer.User is null || peer.User != primaryIdentity.User ||
                    PipePeer.GetAuthenticationId(peer.AccessToken) != PipePeer.GetAuthenticationId(token) ||
                    PipePeer.GetIntegrityLevel(peer.AccessToken) != PipePeer.GetIntegrityLevel(token) ||
                    PipePeer.GetPrivileges(peer.AccessToken) != PipePeer.GetPrivileges(token))
                    throw new UnauthorizedAccessException("Pipe and process security contexts differ.");

                // Groups, restricted SIDs, capabilities (including deny-only attributes).
                foreach (int informationClass in ComparedGroupFields)
                {
                    if (PipePeer.GetGroups(peer.AccessToken, informationClass) !=
                        PipePeer.GetGroups(token, informationClass))
                        throw new UnauthorizedAccessException("Pipe and process token groups differ.");
                }

                // SessionId, Elevation, HasRestrictions, UIAccess, IsAppContainer.
                foreach (int informationClass in ComparedTokenFields)
                {
                    if (PipePeer.GetTokenValue(peer.AccessToken, informationClass) !=
                        PipePeer.GetTokenValue(token, informationClass))
                        throw new UnauthorizedAccessException("Pipe and process token restrictions differ.");
                }

                if (PipePeer.GetTokenValue(token, 29) != 0 &&
                    PipePeer.GetAppContainerSid(peer.AccessToken) != PipePeer.GetAppContainerSid(token))
                    throw new UnauthorizedAccessException("Pipe and process AppContainer SIDs differ.");
            });
            var result = token;
            token = null;
            return result;
        }
        finally
        {
            token?.Dispose();
        }
    }

    internal static unsafe PipeConnection? TryCreate(NamedPipeServerStream stream, AccessLevel accessLevel)
    {
        if (!PInvoke.GetNamedPipeClientProcessId(stream.SafePipeHandle, out uint pid) ||
            pid == 0 ||
            !PInvoke.GetNamedPipeClientSessionId(stream.SafePipeHandle, out uint session))
            return null;

        using var currentProcess = Process.GetCurrentProcess();
        if (session != (uint)currentProcess.SessionId)
            return null;

        // QUERY_LIMITED_INFORMATION works across bitness and does not require
        // access to the peer's modules or virtual memory.
        SafeFileHandle? process = PInvoke.OpenProcess_SafeHandle(PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        int openError = process.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
        try
        {
            if (process.IsInvalid)
            {
                if (openError != ErrorAccessDenied || accessLevel != AccessLevel.Everyone)
                    return null;

                if (!PInvoke.GetNamedPipeClientProcessId(stream.SafePipeHandle, out uint deferredPid) || deferredPid != pid)
                    return null;

                return new PipeConnection(stream, checked((int)pid), exePath: null, clientProcess: null, userVerified: false);
            }

            bool userVerified = false;
            try
            {
                using var token = PipePeer.OpenToken(process, PipePeer.TokenQuery);
                using var peer = new WindowsIdentity(token.DangerousGetHandle());
                using var current = WindowsIdentity.GetCurrent();
                if (peer.User is null || peer.User != current.User)
                    return null;
                userVerified = true;
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorAccessDenied)
            {
                // Medium-integrity hosts cannot open tokens of elevated peers; verify via RunAsClient on first read.
                userVerified = false;
            }

            // Recheck the endpoint after opening the process.
            if (!PInvoke.GetNamedPipeClientProcessId(stream.SafePipeHandle, out uint confirmedPid) || confirmedPid != pid)
                return null;

            string? exePath = QueryProcessImagePath(process);
            if (exePath is null)
                return null;

            var connection = new PipeConnection(stream, checked((int)pid), exePath, process, userVerified);
            process = null; // Ownership transferred to the connection.
            return connection;
        }
        finally
        {
            process?.Dispose();
        }
    }

    private static unsafe string? QueryProcessImagePath(SafeFileHandle process)
    {
        Span<char> stackPath = stackalloc char[512];
        uint size = (uint)stackPath.Length;
        if (PInvoke.QueryFullProcessImageName(process, 0, stackPath, ref size))
            return new string(stackPath[..(int)size]);

        if (Marshal.GetLastPInvokeError() != ErrorInsufficientBuffer)
            return null;

        var heapPath = new char[32768];
        size = (uint)heapPath.Length;
        return PInvoke.QueryFullProcessImageName(process, 0, heapPath, ref size)
            ? new string(heapPath, 0, (int)size)
            : null;
    }

    /// <summary>
    /// Writes the specified message to the underlying stream, appending a newline character at the end.
    /// </summary>
    /// <remarks>This method is thread-safe and ensures that messages are written atomically. The message is
    /// encoded using UTF-8 and terminated with a newline character, which may be required by some protocols or
    /// consumers.</remarks>
    /// <param name="message">The message to write to the stream. Cannot be null.</param>
    /// <exception cref="ObjectDisposedException">Thrown if the connection has been disposed.</exception>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="message"/> is null.</exception>
    public void WriteMessage(string message)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(message);
        if (message.Contains('\n', StringComparison.Ordinal))
            throw new ArgumentException("IPC messages cannot contain newline characters.", nameof(message));

        var payload = Encoding.UTF8.GetBytes(message + "\n");
        _writeLock.Wait();
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            // Omit Stream.Flush() because FlushFileBuffers blocks indefinitely on PLM-suspended UWP clients.
            Stream.Write(payload, 0, payload.Length);
        }
        finally
        {
            try { _writeLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    internal async Task WriteMessageAsync(string message, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(message);
        if (message.Contains('\n', StringComparison.Ordinal))
            throw new ArgumentException("IPC messages cannot contain newline characters.", nameof(message));

        var payload = Encoding.UTF8.GetBytes(message + "\n");
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            await Stream.WriteAsync(payload.AsMemory(), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            try { _writeLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    /// <summary>
    /// Reads a message from the underlying stream, returning the message as a string. The message is expected to be
    /// terminated by a newline character ('\n').
    /// </summary>
    /// <remarks>The returned message does not include the terminating newline character. If the stream is
    /// disconnected or an I/O error occurs during reading, the method returns <see langword="null"/> instead of
    /// throwing an exception.</remarks>
    /// <returns>A string containing the message read from the stream, or <see langword="null"/> if the connection is
    /// disconnected or an I/O error occurs.</returns>
    /// <exception cref="ObjectDisposedException">Thrown if the connection has been disposed.</exception>
    public string? ReadMessage()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        using var bytes = new MemoryStream();
        var buffer = new byte[1];

        try
        {
            while (true)
            {
                int n = Stream.Read(buffer, 0, 1);
                if (n == 0)
                {
                    return null; // disconnected
                }
                if (buffer[0] == (byte)'\n') break; // end of message
                if (bytes.Length >= MaxMessageLength)
                    return null;
                bytes.WriteByte(buffer[0]);
            }
            return Encoding.UTF8.GetString(bytes.GetBuffer(), 0, (int)bytes.Length);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Releases all resources used by the current instance.
    /// </summary>
    /// <remarks>Call this method when you are finished using the object to free unmanaged resources and
    /// perform other cleanup operations. After calling <see cref="Dispose"/>, the object should not be used.</remarks>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { Stream.Dispose(); } catch { }
        _clientProcess?.Dispose();
        _writeLock.Dispose();
    }
}