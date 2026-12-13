// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Globalization;
using System.Xml;

#pragma warning disable CA1031 // Do not catch general exception types

namespace Rebound.Core.Settings;

public static class SettingsManager
{
    private static readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, string>> _cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Lock _writeLock = new();
    private static readonly Lock _watcherLock = new();
    private static FileSystemWatcher? _watcher;
    private static long _cacheVersion;

    internal static void InvalidateCache(string? fileOrAppName)
    {
        Interlocked.Increment(ref _cacheVersion);

        if (string.IsNullOrWhiteSpace(fileOrAppName))
        {
            _cache.Clear();
            return;
        }

        var appName = Path.GetFileNameWithoutExtension(fileOrAppName);
        if (!string.IsNullOrWhiteSpace(appName))
        {
            _cache.TryRemove(appName, out _);
        }
    }

    private static bool EnsureWatcher()
    {
        if (Volatile.Read(ref _watcher) is not null)
        {
            return true;
        }

        var basePath = Variables.ReboundDataFolder;
        if (!Directory.Exists(basePath))
        {
            return false;
        }

        lock (_watcherLock)
        {
            if (_watcher is not null)
            {
                return true;
            }

            FileSystemWatcher? watcher = null;
            try
            {
                watcher = new FileSystemWatcher(basePath)
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime,
                    Filter = "*.xml",
                    IncludeSubdirectories = false,
                };

                var createdWatcher = watcher;
                createdWatcher.Changed += (_, e) => InvalidateCache(e.Name);
                createdWatcher.Created += (_, e) => InvalidateCache(e.Name);
                createdWatcher.Deleted += (_, e) => InvalidateCache(e.Name);
                createdWatcher.Renamed += (_, e) =>
                {
                    InvalidateCache(e.OldName);
                    InvalidateCache(e.Name);
                };
                createdWatcher.Error += (_, _) =>
                {
                    lock (_watcherLock)
                    {
                        Interlocked.Increment(ref _cacheVersion);
                        _cache.Clear();

                        if (ReferenceEquals(_watcher, createdWatcher))
                        {
                            Volatile.Write(ref _watcher, null);
                        }

                        try
                        {
                            createdWatcher.Dispose();
                        }
                        catch
                        {
                        }
                    }
                };
                createdWatcher.EnableRaisingEvents = true;

                Volatile.Write(ref _watcher, createdWatcher);
                return true;
            }
            catch
            {
                watcher?.Dispose();
                return false;
            }
        }
    }

    private static bool TryGetValidatedFilePath(string appName, out string normalizedAppName, out string filePath)
    {
        normalizedAppName = string.Empty;
        filePath = string.Empty;

        if (string.IsNullOrWhiteSpace(appName))
        {
            return false;
        }

        if (appName.Contains("..", StringComparison.Ordinal) ||
            appName.IndexOfAny(['\\', '/', ':']) >= 0 ||
            appName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return false;
        }

        var baseDir = Path.GetFullPath(Variables.ReboundDataFolder);
        var trimmedBaseDir = baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var candidate = Path.GetFullPath(Path.Combine(trimmedBaseDir, $"{appName}.xml"));
        var candidateDir = Path.GetDirectoryName(candidate);

        if (!string.Equals(candidateDir, trimmedBaseDir, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        normalizedAppName = appName;
        filePath = candidate;
        return true;
    }

    private static XmlDocument? TryLoadDocument(string filePath)
    {
        if (!File.Exists(filePath))
        {
            return null;
        }

        var readerSettings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null
        };

        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = XmlReader.Create(stream, readerSettings);
                var doc = new XmlDocument { XmlResolver = null };
                doc.Load(reader);
                return doc;
            }
            catch (IOException) when (attempt < 2)
            {
                Thread.Sleep(15);
            }
        }

        return null;
    }

    private static Dictionary<string, string> ExtractSettings(XmlElement? rootElement)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (rootElement is null)
        {
            return map;
        }

        foreach (XmlNode node in rootElement.ChildNodes)
        {
            if (node is XmlElement element)
            {
                map[element.Name] = element.InnerText;
            }
        }

        return map;
    }

    private static XmlElement? FindSettingElement(XmlElement rootElement, string key)
    {
        foreach (XmlNode node in rootElement.ChildNodes)
        {
            if (node is XmlElement element && string.Equals(element.Name, key, StringComparison.Ordinal))
            {
                return element;
            }
        }

        return null;
    }

    public static T? GetValue<T>(string key, string appName, T? defaultValue = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(key) || !TryGetValidatedFilePath(appName, out var normalizedAppName, out var filePath))
            {
                return defaultValue;
            }

            var watcherActive = EnsureWatcher();

            if (!_cache.TryGetValue(normalizedAppName, out var settings))
            {
                var version = Volatile.Read(ref _cacheVersion);
                var doc = TryLoadDocument(filePath);
                settings = ExtractSettings(doc?.DocumentElement);

                if (watcherActive && Volatile.Read(ref _watcher) is not null && Volatile.Read(ref _cacheVersion) == version)
                {
                    _cache[normalizedAppName] = settings;
                }
            }

            if (settings.TryGetValue(key, out var rawValue))
            {
                var targetType = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
                if (targetType == typeof(string))
                {
                    return (T)(object)rawValue;
                }

                var value = Convert.ChangeType(rawValue, targetType, CultureInfo.InvariantCulture);
                return (T)value;
            }

            return defaultValue;
        }
        catch (Exception ex)
        {
            ReboundLogger.WriteToLog(
                "Settings GetValue",
                $"Error retrieving setting value {key} for {appName}",
                LogMessageSeverity.Error,
                ex);
            return defaultValue;
        }
    }

    public static void SetValue<T>(string key, string appName, T newValue)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(key) || !TryGetValidatedFilePath(appName, out var normalizedAppName, out var filePath))
            {
                return;
            }

            XmlConvert.VerifyName(key);

            var serializedValue = Convert.ToString(newValue, CultureInfo.InvariantCulture) ?? string.Empty;

            lock (_writeLock)
            {
                var localAppDataPath = Variables.ReboundDataFolder;
                if (!Directory.Exists(localAppDataPath))
                {
                    Directory.CreateDirectory(localAppDataPath);
                }

                var watcherActive = EnsureWatcher();

                XmlDocument doc;
                try
                {
                    doc = TryLoadDocument(filePath) ?? new XmlDocument { XmlResolver = null };
                }
                catch (XmlException)
                {
                    doc = new XmlDocument { XmlResolver = null };
                }

                if (doc.DocumentElement is null)
                {
                    doc.RemoveAll();
                    var declaration = doc.CreateXmlDeclaration("1.0", "utf-8", null);
                    doc.AppendChild(declaration);

                    var root = doc.CreateElement("Settings");
                    doc.AppendChild(root);
                }

                var rootElement = doc.DocumentElement!;
                var settingNode = FindSettingElement(rootElement, key);
                if (settingNode is not null)
                {
                    settingNode.InnerText = serializedValue;
                }
                else
                {
                    var newElement = doc.CreateElement(key);
                    newElement.InnerText = serializedValue;
                    rootElement.AppendChild(newElement);
                }

                var tempPath = Path.Combine(localAppDataPath, $"{normalizedAppName}.{Guid.NewGuid():N}.tmp");
                try
                {
                    doc.Save(tempPath);

                    for (var attempt = 0; attempt < 3; attempt++)
                    {
                        try
                        {
                            File.Move(tempPath, filePath, overwrite: true);
                            break;
                        }
                        catch (IOException) when (attempt < 2)
                        {
                            Thread.Sleep(15);
                        }
                    }
                }
                finally
                {
                    if (File.Exists(tempPath))
                    {
                        try { File.Delete(tempPath); }
                        catch { }
                    }
                }

                Interlocked.Increment(ref _cacheVersion);

                if (watcherActive && Volatile.Read(ref _watcher) is not null)
                {
                    _cache[normalizedAppName] = ExtractSettings(rootElement);
                }
                else
                {
                    _cache.TryRemove(normalizedAppName, out _);
                }
            }
        }
        catch (Exception ex)
        {
            ReboundLogger.WriteToLog(
                "Settings SetValue",
                $"Error setting value {key} for {appName}",
                LogMessageSeverity.Error,
                ex);
        }
    }
}