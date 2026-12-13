// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using CommunityToolkit.Mvvm.ComponentModel;
using Rebound.Core.Settings;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;

#pragma warning disable CA1031 // Do not catch general exception types

namespace Rebound.Cleanup.Items;

/// <summary>
/// Represents a cleanable item with specific targets for
/// cleaning and visual properties for UI binding.
/// </summary>
internal partial class CleanItem : ObservableObject
{
    [ObservableProperty] public partial string Name { get; set; } = string.Empty;

    [ObservableProperty] public partial string ImagePath { get; set; } = string.Empty;

    [ObservableProperty] public partial string ItemID { get; set; } = string.Empty;

    [ObservableProperty] public partial string Description { get; set; } = string.Empty;

    [ObservableProperty] public partial long Size { get; set; } = 0;

    [ObservableProperty] public partial int FileCount { get; set; } = 0;

    [ObservableProperty] public partial bool IsChecked { get; set; } = false;

    [ObservableProperty] public partial bool IsEnumerated { get; set; } = false;

    public CleanTarget[] CleanTargets { get; set; } = [];

    public string LaunchTargetPath { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    private bool _defaultIsChecked;

    public CleanItem(bool defaultIsChecked)
        => _defaultIsChecked = defaultIsChecked;

    partial void OnItemIDChanged(string value)
        => IsChecked = SettingsManager.GetValue($"IsChecked{ConvertStringToNumericString(ItemID)}", "cleanmgr", _defaultIsChecked);

    partial void OnIsCheckedChanged(bool oldValue, bool newValue)
        => SettingsManager.SetValue($"IsChecked{ConvertStringToNumericString(ItemID)}", "cleanmgr", newValue);

    public static string ConvertStringToNumericString(string input)
    {
        var numericString = new StringBuilder();
        foreach (var c in input)
        {
            numericString.Append((int)c);
        }
        return numericString.ToString();
    }
}

/// <summary>
/// Specifies the depth of the search when enumerating files in a directory.
/// </summary>
internal enum SearchDepth
{
    /// <summary>
    /// Only searches the containing files of the specified directory.
    /// </summary>
    TopDirectoryOnly,

    /// <summary>
    /// Recursively searches everything inside the directory.
    /// </summary>
    AllDirectories
}

internal delegate bool FileNamePredicate(ReadOnlySpan<char> fileName);

internal enum DesktopIniSkipMode
{
    All,
    RootOnly
}

internal static class NativeFileEnumerator
{
    private static readonly long ProgressIntervalTicks = (long)(Stopwatch.Frequency * 0.15);

    private static string BuildSearchPattern(string directoryPath)
    {
        string trimmed = directoryPath.TrimEnd('\\', '/');
        if (trimmed.StartsWith(@"\\?\", StringComparison.Ordinal))
            return trimmed + @"\*";
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal))
            return @"\\?\UNC\" + trimmed[2..] + @"\*";
        return @"\\?\" + trimmed + @"\*";
    }

    public static unsafe (long size, int count) EnumerateDirectory(
        string rootPath,
        bool recursive,
        DesktopIniSkipMode desktopIniSkipMode,
        FileNamePredicate? fileNameFilter,
        Func<FileInfo, bool>? fallbackFileFilter,
        IProgress<(long size, int count, string itemPath)>? progressReporter,
        CancellationToken cancellationToken)
    {
        string normalizedRoot = Path.GetFullPath(rootPath);
        long totalSize = 0;
        int totalFileCount = 0;
        long batchSize = 0;
        int batchCount = 0;
        string lastReportedPath = string.Empty;
        long lastReportTimestamp = Stopwatch.GetTimestamp();

        var stack = new Stack<(string Directory, bool IsRoot)>();
        stack.Push((normalizedRoot, true));

        WIN32_FIND_DATAW findData = default;
        WIN32_FIND_DATAW* pFindData = &findData;

        while (stack.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var (currentDir, isRoot) = stack.Pop();
            string searchPattern = BuildSearchPattern(currentDir);

            HANDLE handle;
            fixed (char* pszPattern = searchPattern)
            {
                handle = PInvoke.FindFirstFileEx(
                    new PCWSTR(pszPattern),
                    FINDEX_INFO_LEVELS.FindExInfoBasic,
                    pFindData,
                    FINDEX_SEARCH_OPS.FindExSearchNameMatch,
                    null,
                    FIND_FIRST_EX_FLAGS.FIND_FIRST_EX_LARGE_FETCH);
            }

            if ((nint)handle is 0 or -1)
                continue;

            bool skipDesktopIniHere = desktopIniSkipMode == DesktopIniSkipMode.All || isRoot;

            try
            {
                do
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    ReadOnlySpan<char> rawName = new((char*)&pFindData->cFileName, 260);
                    int nullIndex = rawName.IndexOf('\0');
                    ReadOnlySpan<char> fileName = nullIndex >= 0 ? rawName[..nullIndex] : rawName;

                    if (fileName.Length == 0 ||
                        (fileName.Length == 1 && fileName[0] == '.') ||
                        (fileName.Length == 2 && fileName[0] == '.' && fileName[1] == '.'))
                    {
                        continue;
                    }

                    var attributes = (FILE_FLAGS_AND_ATTRIBUTES)pFindData->dwFileAttributes;
                    if ((attributes & FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                        continue;

                    if ((attributes & FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_DIRECTORY) != 0)
                    {
                        if (recursive)
                            stack.Push((Path.Join(currentDir.AsSpan(), fileName), false));

                        continue;
                    }

                    if (skipDesktopIniHere &&
                        fileName.Equals("desktop.ini".AsSpan(), StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (fileNameFilter is not null)
                    {
                        if (!fileNameFilter(fileName))
                            continue;
                    }
                    else if (fallbackFileFilter is not null)
                    {
                        try
                        {
                            var fileInfo = new FileInfo(Path.Join(currentDir.AsSpan(), fileName));
                            if (!fallbackFileFilter(fileInfo))
                                continue;
                        }
                        catch
                        {
                            continue;
                        }
                    }

                    long fileSize = ((long)pFindData->nFileSizeHigh << 32) | pFindData->nFileSizeLow;
                    totalSize += fileSize;
                    totalFileCount++;
                    batchSize += fileSize;
                    batchCount++;

                    long now = Stopwatch.GetTimestamp();
                    if (now - lastReportTimestamp >= ProgressIntervalTicks)
                    {
                        lastReportedPath = Path.Join(currentDir.AsSpan(), fileName);
                        progressReporter?.Report((batchSize, batchCount, lastReportedPath));
                        batchSize = 0;
                        batchCount = 0;
                        lastReportTimestamp = now;
                    }
                }
                while (PInvoke.FindNextFile(handle, pFindData));
            }
            finally
            {
                _ = PInvoke.FindClose(handle);
            }
        }

        if (batchCount > 0)
        {
            progressReporter?.Report((
                batchSize,
                batchCount,
                string.IsNullOrEmpty(lastReportedPath) ? normalizedRoot : lastReportedPath));
        }

        return (totalSize, totalFileCount);
    }
}

internal class CleanTarget
{
    private static readonly Func<FileInfo, bool> DefaultFileFilter = static _ => true;

    /// <summary>
    /// The target path for the clean target to search.
    /// </summary>
    public string Path { get; set; } = string.Empty;

    public SearchDepth Depth { get; set; } = SearchDepth.TopDirectoryOnly;

    /// <summary>
    /// A predicate filter gives you 100% control over file matching (Regex, extensions, names, etc.)
    /// </summary>
    public Func<FileInfo, bool> FileFilter { get; set; } = DefaultFileFilter;

    /// <summary>
    /// Optional allocation-free filename filter used during fast native enumeration.
    /// </summary>
    public FileNamePredicate? FileNameFilter { get; set; }

    /// <summary>
    /// If this is set, the execution engine skips default deletion 
    /// and invokes this delegate instead, passing the target's 
    /// path and context.
    /// </summary>
    public Func<CleanTarget, IProgress<(long size, int count, string itemPath)>, CancellationToken, Task>? CustomDeleteAction { get; set; }

    /// <summary>
    /// If this is set, the execution engine skips default deletion 
    /// and invokes this delegate instead, passing the target's 
    /// path and context.
    /// </summary>
    public Func<CleanTarget, IProgress<(long size, int count, string itemPath)>, CancellationToken, Task<(long size, int count)>>? CustomEnumerateAction { get; set; }

    /// <summary>
    /// If true, empty subdirectories will be deleted
    /// at once with their containing files. If false,
    /// all directories will remain in place and only the
    /// files inside will be deleted.
    /// </summary>
    public bool DeleteEmptySubdirectories { get; set; }

    /// <summary>
    /// Deletes every file specified by <see cref="FileFilter"/> and reports live progress.
    /// </summary>
    public async Task ExecuteCleanAsync(
        IProgress<(long size, int count, string itemPath)> progressReporter,
        CancellationToken cancellationToken)
    {
        // If a custom action was assigned, execute it and exit
        if (CustomDeleteAction != null)
        {
            await CustomDeleteAction(this, progressReporter, cancellationToken).ConfigureAwait(false);
            return;
        }

        // Default action
        await Task.Run(() =>
        {
            if (File.Exists(Path))
            {
                var fileInfo = new FileInfo(Path);
                if (fileInfo.Name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)
                    || (fileInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                    return;

                if (FileFilter(fileInfo))
                {
                    try
                    {
                        long size = fileInfo.Length;
                        fileInfo.Attributes = FileAttributes.Normal;
                        fileInfo.Delete();
                        progressReporter?.Report((size, 1, fileInfo.FullName));
                    }
                    catch { /* locked/in use */ }
                }
                return;
            }

            if (!Directory.Exists(Path)) return;

            var dirInfo = new DirectoryInfo(Path);
            if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                return;

            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = Depth == SearchDepth.AllDirectories,
                AttributesToSkip = FileAttributes.ReparsePoint
            };

            long batchSize = 0;
            int batchCount = 0;
            string lastReportedFilePath = string.Empty;
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();

            // Use EnumerateFiles with options instead of SearchOption
            foreach (FileInfo file in dirInfo.EnumerateFiles("*", options))
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    if (file.Name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (FileFilter(file))
                    {
                        long fileSize = file.Length;

                        file.Attributes = FileAttributes.Normal;
                        file.Delete();

                        // Accumulate progress metrics only on a successful deletion
                        batchSize += fileSize;
                        batchCount++;
                        lastReportedFilePath = file.FullName;

                        if (stopwatch.ElapsedMilliseconds > 100)
                        {
                            progressReporter?.Report((batchSize, batchCount, lastReportedFilePath));

                            batchSize = 0;
                            batchCount = 0;
                            stopwatch.Restart();
                        }
                    }
                }
                catch { /* skip locked/in use */ }
            }

            // Flush any remaining completed deletions left in the final batch window BEFORE folder cleanup
            if (batchCount > 0)
            {
                progressReporter?.Report((batchSize, batchCount, lastReportedFilePath));
            }

            // ---- Post-Deletion Directory Cleanup ----
            if (Depth == SearchDepth.AllDirectories && DeleteEmptySubdirectories)
            {
                try
                {
                    var dirOptions = new EnumerationOptions
                    {
                        IgnoreInaccessible = true,
                        RecurseSubdirectories = true,
                        AttributesToSkip = FileAttributes.ReparsePoint
                    };

                    // Enumerate all subdirectories, sorting by path length descending 
                    // to guarantee we process the deepest child folders first.
                    var subDirs = dirInfo.GetDirectories("*", dirOptions)
                                         .OrderByDescending(d => d.FullName.Length);

                    foreach (var subDir in subDirs)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        try
                        {
                            if ((subDir.Attributes & FileAttributes.ReparsePoint) != 0)
                                continue;

                            if (!subDir.EnumerateFileSystemInfos().Any())
                            {
                                // Strip system/hidden/readonly attributes on the folder if necessary
                                if ((subDir.Attributes & FileAttributes.ReadOnly) != 0 ||
                                    (subDir.Attributes & FileAttributes.Hidden) != 0)
                                {
                                    subDir.Attributes = FileAttributes.Normal;
                                }

                                subDir.Delete(recursive: false);
                            }
                        }
                        catch (IOException) { /* Directory is locked or became non-empty */ }
                        catch (UnauthorizedAccessException) { /* Insufficient permissions */ }
                    }
                }
                catch (Exception) { /* Guard against top-level directory access issues */ }
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Enumerates the contents of the target item.
    /// </summary>
    /// <returns>
    /// A tuple containing the size of the files in bytes and their number.
    /// </returns>
    public async Task<(long size, int count)> EnumerateAsync(
        IProgress<(long size, int count, string itemPath)> progressReporter,
        CancellationToken cancellationToken)
    {
        if (CustomEnumerateAction != null)
            return await CustomEnumerateAction(this, progressReporter, cancellationToken).ConfigureAwait(false);

        return await Task.Run(() =>
        {
            if (File.Exists(Path))
            {
                var fileInfo = new FileInfo(Path);
                if (fileInfo.Name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)
                    || (fileInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                    return (0L, 0);

                bool matches = FileNameFilter is not null
                    ? FileNameFilter(fileInfo.Name.AsSpan())
                    : FileFilter(fileInfo);

                if (matches)
                {
                    long length = fileInfo.Length;
                    progressReporter?.Report((length, 1, fileInfo.FullName));
                    return (length, 1);
                }
                return (0L, 0);
            }

            if (!Directory.Exists(Path))
                return (0L, 0);

            try
            {
                if ((File.GetAttributes(Path) & FileAttributes.ReparsePoint) != 0)
                    return (0L, 0);

                var fallbackFilter = FileNameFilter is null && !ReferenceEquals(FileFilter, DefaultFileFilter)
                    ? FileFilter
                    : null;

                return NativeFileEnumerator.EnumerateDirectory(
                    Path,
                    recursive: Depth == SearchDepth.AllDirectories,
                    desktopIniSkipMode: DesktopIniSkipMode.All,
                    fileNameFilter: FileNameFilter,
                    fallbackFileFilter: fallbackFilter,
                    progressReporter: progressReporter,
                    cancellationToken: cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return (0L, 0);
            }
        }, cancellationToken).ConfigureAwait(false);
    }
}