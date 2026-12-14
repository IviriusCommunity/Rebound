// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using Rebound.Core;
using Rebound.Core.Storage;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;

#pragma warning disable CA1031 // Do not catch general exception types

namespace Rebound.ServiceHost.Modules;

/// <summary>
/// Publishes a read-only seqlock hash table of active .prassoc basenames in a session-local
/// memory-mapped section so Rebound.Forge.Hooks.Launcher can skip NTFS lookups for unredirected launches.
/// </summary>
internal sealed unsafe partial class ProgramAssociationCache : IDisposable
{
    private const uint IndexMagic = 0x52425041u;
    private const uint IndexVersion = 1u;
    private const uint MappingSize = 65536u;
    private const uint DefaultCapacity = 256u;
    private const uint MaxCapacity = 4096u;
    private const uint FlagBypassToNtfs = 1u;
    private const int DebounceMs = 150;

    private const uint PageReadWrite = 0x04u;
    private const uint FileMapReadWrite = 0x0006u;
    private const int SectionAllAccess = 0x000F001F;
    private const int SectionReadOnlyAccess = 0x00020005; // READ_CONTROL | SECTION_QUERY | SECTION_MAP_READ

    private readonly string _associationsDirectory = Variables.ReboundProgramAssociationsFolder;
    private readonly Lock _gate = new();
    private nint _mappingHandle;
    private void* _view;
    private FileSystemWatcher? _watcher;
    private Timer? _debounceTimer;
    private bool _started;
    private bool _disposed;

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public uint Length;
        public void* SecurityDescriptor;
        public int InheritHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PrassocIndexHeader
    {
        public uint Magic;
        public uint Version;
        public uint Seq;
        public uint Capacity;
        public uint Count;
        public uint Flags;
        public ulong Reserved;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileMappingW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateFileMappingW(
        nint hFile,
        SecurityAttributes* lpFileMappingAttributes,
        uint flProtect,
        uint dwMaximumSizeHigh,
        uint dwMaximumSizeLow,
        string lpName);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", EntryPoint = "MapViewOfFile", SetLastError = true)]
    private static partial void* MapViewOfFile(
        nint hFileMappingObject,
        uint dwDesiredAccess,
        uint dwFileOffsetHigh,
        uint dwFileOffsetLow,
        nuint dwNumberOfBytesToMap);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", EntryPoint = "UnmapViewOfFile", SetLastError = true)]
    private static partial int UnmapViewOfFile(void* lpBaseAddress);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", EntryPoint = "CloseHandle", SetLastError = true)]
    private static partial int CloseHandle(nint hObject);

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed || _started)
                return;

            if (IsReparsePoint(_associationsDirectory))
            {
                ReboundLogger.WriteToLog(
                    "Program associations",
                    "Refusing to index program associations because the directory is a reparse point.",
                    LogMessageSeverity.Error);
                return;
            }

            DirectoryEx.Create(_associationsDirectory);

            int sessionId;
            using (var currentProcess = Process.GetCurrentProcess())
            {
                sessionId = currentProcess.SessionId;
            }

            string mappingName = string.Create(
                CultureInfo.InvariantCulture,
                $"Global\\Rebound_PrassocIndex_{sessionId}");

            byte[] securityDescriptorBytes = BuildReadOnlyUserSecurityDescriptor();
            nint handle;
            fixed (byte* sdPtr = securityDescriptorBytes)
            {
                var sa = new SecurityAttributes
                {
                    Length = (uint)sizeof(SecurityAttributes),
                    SecurityDescriptor = sdPtr,
                    InheritHandle = 0
                };

                handle = CreateFileMappingW(
                    (nint)(-1),
                    &sa,
                    PageReadWrite,
                    0u,
                    MappingSize,
                    mappingName);
            }

            if (handle == 0)
            {
                throw new Win32Exception(
                    Marshal.GetLastPInvokeError(),
                    $"CreateFileMappingW failed for '{mappingName}'.");
            }

            void* view = MapViewOfFile(handle, FileMapReadWrite, 0u, 0u, MappingSize);
            if (view is null)
            {
                int error = Marshal.GetLastPInvokeError();
                _ = CloseHandle(handle);
                throw new Win32Exception(error, $"MapViewOfFile failed for '{mappingName}'.");
            }

            _mappingHandle = handle;
            _view = view;
            _debounceTimer = new Timer(OnDebounceElapsed, null, Timeout.Infinite, Timeout.Infinite);

            var watcher = new FileSystemWatcher(_associationsDirectory)
            {
                Filter = "*",
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime
            };

            watcher.Created += OnDirectoryChanged;
            watcher.Changed += OnDirectoryChanged;
            watcher.Deleted += OnDirectoryChanged;
            watcher.Renamed += OnDirectoryRenamed;
            watcher.Error += OnWatcherError;
            _watcher = watcher;
            watcher.EnableRaisingEvents = true;

            _started = true;

            // Populate synchronously so hooks injected right after Start() see the initial snapshot.
            RebuildIndexLocked();
        }
    }

    private static bool IsReparsePoint(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
            return false;

        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static byte[] BuildReadOnlyUserSecurityDescriptor()
    {
        using var identity = WindowsIdentity.GetCurrent();
        SecurityIdentifier userSid = identity.User
            ?? throw new InvalidOperationException("Current user SID unavailable.");

        var dacl = new DiscretionaryAcl(isContainer: false, isDS: false, capacity: 4);
        dacl.AddAccess(
            AccessControlType.Deny,
            new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            SectionAllAccess,
            InheritanceFlags.None,
            PropagationFlags.None);
        dacl.AddAccess(
            AccessControlType.Allow,
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            SectionAllAccess,
            InheritanceFlags.None,
            PropagationFlags.None);
        dacl.AddAccess(
            AccessControlType.Allow,
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            SectionAllAccess,
            InheritanceFlags.None,
            PropagationFlags.None);
        dacl.AddAccess(
            AccessControlType.Allow,
            userSid,
            SectionReadOnlyAccess,
            InheritanceFlags.None,
            PropagationFlags.None);

        var descriptor = new CommonSecurityDescriptor(
            isContainer: false,
            isDS: false,
            ControlFlags.DiscretionaryAclPresent | ControlFlags.DiscretionaryAclProtected,
            owner: null,
            group: null,
            systemAcl: null,
            discretionaryAcl: dacl);

        byte[] bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        return bytes;
    }

    private void OnDirectoryChanged(object sender, FileSystemEventArgs e)
    {
        if (IsPrassocPath(e.FullPath))
            ScheduleRebuild();
    }

    private void OnDirectoryRenamed(object sender, RenamedEventArgs e)
    {
        if (IsPrassocPath(e.FullPath) || IsPrassocPath(e.OldFullPath))
            ScheduleRebuild();
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        if (e.GetException() is InternalBufferOverflowException)
        {
            ScheduleRebuild();
            return;
        }

        lock (_gate)
        {
            if (_disposed)
                return;

            MarkBypassLocked();
            _debounceTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    private static bool IsPrassocPath(string? path) =>
        !string.IsNullOrEmpty(path) &&
        path.EndsWith(".prassoc", StringComparison.OrdinalIgnoreCase);

    private void ScheduleRebuild()
    {
        lock (_gate)
        {
            if (_disposed || _debounceTimer is null)
                return;

            // Mark dirty immediately so lookups during the debounce window fall through to NTFS
            // instead of returning a stale negative cache hit for a newly written .prassoc file.
            MarkBypassLocked();
            _debounceTimer.Change(DebounceMs, Timeout.Infinite);
        }
    }

    private void OnDebounceElapsed(object? state)
    {
        lock (_gate)
        {
            if (_disposed || _view is null)
                return;

            try
            {
                RebuildIndexLocked();
            }
            catch (Exception ex)
            {
                MarkBypassLocked();
                ReboundLogger.WriteToLog(
                    "Program associations",
                    "Failed to refresh memory-mapped program association index.",
                    LogMessageSeverity.Warning,
                    ex);
            }
        }
    }

    private void MarkBypassLocked()
    {
        if (_view is null)
            return;

        var header = (PrassocIndexHeader*)_view;
        uint seq = Volatile.Read(ref header->Seq);
        if ((seq & 1u) != 0u)
            seq++;

        Volatile.Write(ref header->Seq, seq + 1u);
        Thread.MemoryBarrier();
        Volatile.Write(ref header->Flags, FlagBypassToNtfs);
        Thread.MemoryBarrier();
        Volatile.Write(ref header->Seq, seq + 2u);
    }

    private void RebuildIndexLocked()
    {
        if (_view is null)
            return;

        var hashes = new HashSet<ulong>();
        if (Directory.Exists(_associationsDirectory))
        {
            foreach (string path in Directory.EnumerateFiles(_associationsDirectory, "*.prassoc"))
            {
                string fileName = Path.GetFileName(path);
                if (fileName.Length <= ".prassoc".Length ||
                    !fileName.EndsWith(".prassoc", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                ReadOnlySpan<char> stem = fileName.AsSpan(0, fileName.Length - ".prassoc".Length);
                if (TryComputeAsciiPrassocHash(stem, out ulong hash))
                    hashes.Add(hash);
            }
        }

        uint capacity = DefaultCapacity;
        while (capacity < MaxCapacity && (uint)hashes.Count * 2u >= capacity)
            capacity <<= 1;

        uint flags = 0u;
        uint count = (uint)hashes.Count;
        ulong[]? slots = null;

        if ((uint)hashes.Count * 2u > MaxCapacity)
        {
            flags = FlagBypassToNtfs;
            count = 0u;
            capacity = DefaultCapacity;
        }
        else
        {
            slots = new ulong[capacity];
            uint mask = capacity - 1u;
            foreach (ulong hash in hashes)
            {
                uint index = (uint)hash & mask;
                while (slots[index] != 0UL)
                    index = (index + 1u) & mask;
                slots[index] = hash;
            }
        }

        PublishTableLocked(slots, capacity, count, flags);
    }

    private void PublishTableLocked(ulong[]? slots, uint capacity, uint count, uint flags)
    {
        var header = (PrassocIndexHeader*)_view;
        var slotPtr = (ulong*)((byte*)_view + sizeof(PrassocIndexHeader));

        uint seq = Volatile.Read(ref header->Seq);
        if ((seq & 1u) != 0u)
            seq++;

        Volatile.Write(ref header->Seq, seq + 1u);
        Thread.MemoryBarrier();

        Volatile.Write(ref header->Version, IndexVersion);
        Volatile.Write(ref header->Capacity, capacity);
        Volatile.Write(ref header->Count, count);
        Volatile.Write(ref header->Flags, flags);
        Volatile.Write(ref header->Reserved, 0UL);

        if (slots is not null)
        {
            for (uint i = 0; i < capacity; i++)
                Volatile.Write(ref slotPtr[i], slots[i]);
        }

        Volatile.Write(ref header->Magic, IndexMagic);
        Thread.MemoryBarrier();
        Volatile.Write(ref header->Seq, seq + 2u);
    }

    private static bool TryComputeAsciiPrassocHash(ReadOnlySpan<char> name, out ulong hash)
    {
        const ulong offsetBasis = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;

        ulong h = offsetBasis;
        unchecked
        {
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (c >= 0x80)
                {
                    hash = 0UL;
                    return false;
                }

                byte b = (c >= 'A' && c <= 'Z') ? (byte)(c + 32) : (byte)c;
                h ^= b;
                h *= prime;
            }
        }

        hash = h == 0UL ? 1UL : h;
        return true;
    }

    public void Dispose()
    {
        FileSystemWatcher? watcher;
        Timer? timer;

        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            watcher = _watcher;
            timer = _debounceTimer;
            _watcher = null;
            _debounceTimer = null;

            if (_view is not null)
            {
                var header = (PrassocIndexHeader*)_view;
                uint seq = Volatile.Read(ref header->Seq);
                if ((seq & 1u) != 0u)
                    seq++;

                Volatile.Write(ref header->Seq, seq + 1u);
                Thread.MemoryBarrier();
                Volatile.Write(ref header->Magic, 0u);
                Volatile.Write(ref header->Flags, FlagBypassToNtfs);
                Volatile.Write(ref header->Count, 0u);
                Thread.MemoryBarrier();
                Volatile.Write(ref header->Seq, seq + 2u);
                Thread.MemoryBarrier();

                _ = UnmapViewOfFile(_view);
                _view = null;
            }

            if (_mappingHandle != 0)
            {
                _ = CloseHandle(_mappingHandle);
                _mappingHandle = 0;
            }
        }

        if (watcher is not null)
        {
            try { watcher.EnableRaisingEvents = false; } catch { }
            watcher.Created -= OnDirectoryChanged;
            watcher.Changed -= OnDirectoryChanged;
            watcher.Deleted -= OnDirectoryChanged;
            watcher.Renamed -= OnDirectoryRenamed;
            watcher.Error -= OnWatcherError;
            watcher.Dispose();
        }

        timer?.Dispose();
    }
}
