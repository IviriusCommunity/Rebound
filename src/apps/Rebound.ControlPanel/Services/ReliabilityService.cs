// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Rebound.ControlPanel.Models;
using Rebound.Core.Native.Windows;
using Rebound.Core.Native.Wrappers;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Rebound.ControlPanel.Services;

/// <summary>
/// Reads Windows reliability data from the Event Log (primary) and WMI
/// Win32_ReliabilityStabilityMetrics (fallback cross-check).
/// All EVT operations are P/Invoked directly into wevtapi.dll.
/// </summary>
internal static partial class ReliabilityService
{
    /// <summary>
    /// Loads reliability data for the past <paramref name="daysBack"/> calendar
    /// days (inclusive of today). Returns one <see cref="ReliabilityDay"/> per
    /// day, sorted ascending (oldest first), so index 0 = oldest and the last
    /// element = today.
    /// </summary>
    /// <param name="daysBack">
    /// How many days back to query for.
    /// </param>
    public static async Task<List<ReliabilityDay>> LoadAsync(int daysBack = 28)
    {
        // EVT queries are blocking; hop off the main thread.
        return await Task.Run(() => LoadInternal(daysBack)).ConfigureAwait(true);
    }

    private static readonly ConcurrentDictionary<string, CachedIconEntry> IconCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim IconLoadGate = new(4, 4);

    private static readonly EventSource[] Sources =
    [
        // App crashes (Event ID 1000)
        new("Application",
            "*[System[(EventID=1000)]]",
            ReliabilityEventKind.Error,
            doc => BuildAppFaultSummary(doc, "Stopped working")),

        // App hangs (Event ID 1002)
        new("Application",
            "*[System[(EventID=1002)]]",
            ReliabilityEventKind.Error,
            doc => BuildAppFaultSummary(doc, "Stopped responding")),

        // BugCheck / BSOD (Event ID 1001, source BugCheck in System log)
        new("System",
            "*[System[Provider[@Name='BugCheck'] and (EventID=1001)]]",
            ReliabilityEventKind.Error,
            _ => ("System", "Blue screen of death")),

        // Unexpected shutdown / kernel power (Event ID 41)
        new("System",
            "*[System[Provider[@Name='Microsoft-Windows-Kernel-Power'] and (EventID=41)]]",
            ReliabilityEventKind.Error,
            _ => ("System", "Unexpected shutdown")),

        // Failed Windows Update (WUClient ID 20 = download failed, 24 = install failed)
        new("System",
            "*[System[Provider[@Name='Microsoft-Windows-WindowsUpdateClient'] and (EventID=20 or EventID=24)]]",
            ReliabilityEventKind.Warning,
            doc => BuildUpdateSummary(doc, failed: true)),

        // Diagnostics-Performance boot degradation (IDs 100/101)
        new("Microsoft-Windows-Diagnostics-Performance/Operational",
            "*[System[(EventID=100 or EventID=101)]]",
            ReliabilityEventKind.Warning,
            _ => ("Windows", "Boot performance degradation")),

        // Diagnostics-Performance shutdown degradation (IDs 200/201)
        new("Microsoft-Windows-Diagnostics-Performance/Operational",
            "*[System[(EventID=200 or EventID=201)]]",
            ReliabilityEventKind.Warning,
            _ => ("Windows", "Shutdown performance degradation")),

        // Successful Windows Update (IDs 19 = install success, 43 = download success)
        new("System",
            "*[System[Provider[@Name='Microsoft-Windows-WindowsUpdateClient'] and (EventID=19 or EventID=43)]]",
            ReliabilityEventKind.Informational,
            doc => BuildUpdateSummary(doc, failed: false)),

        // Successful application recovery via WER (Application ID 1001)
        new("Application",
            "*[System[Provider[@Name='Windows Error Reporting'] and (EventID=1001)]]",
            ReliabilityEventKind.Informational,
            BuildProblemReportSummary),

        // User logon/logoff (Winlogon IDs 7001/7002)
        new("Microsoft-Windows-Winlogon/Operational",
            "*[System[(EventID=7001 or EventID=7002)]]",
            ReliabilityEventKind.Informational,
            BuildLogonSummary),
    ];

    // Per-event penalty applied to the day's raw score before clamping.
    // The score starts at 10.0 and is driven down by penalties, then decayed.
    private static double PenaltyFor(ReliabilityEventKind kind, string summary) => kind switch
    {
        ReliabilityEventKind.Error when summary.Contains("Blue screen", StringComparison.OrdinalIgnoreCase) => 8.0,
        ReliabilityEventKind.Error when summary.Contains("Unexpected shutdown", StringComparison.OrdinalIgnoreCase) => 4.0,
        ReliabilityEventKind.Error when summary.Contains("Stopped responding", StringComparison.OrdinalIgnoreCase) => 1.5,
        ReliabilityEventKind.Error => 2.5,
        ReliabilityEventKind.Warning => 0.5,
        _ => 0.0,
    };

    private static List<ReliabilityDay> LoadInternal(int daysBack)
    {
        // Calculate the days back
        var today = DateOnly.FromDateTime(DateTime.Now);
        var windowStart = today.AddDays(-(daysBack - 1));

        // Build a day-keyed dictionary
        var dayMap = new Dictionary<DateOnly, List<ReliabilityEvent>>();
        for (var d = windowStart; d <= today; d = d.AddDays(1))
            dayMap[d] = [];

        // Query each source channel
        foreach (var source in Sources)
            QueryChannel(source, windowStart, today, dayMap);

        // Compute a fallback stability index.

        // Windows exposes its own Reliability Monitor score through
        // Win32_ReliabilityStabilityMetrics.SystemStabilityIndex, and we prefer that
        // when available. The exact Windows formula is not publicly documented, so this
        // fallback intentionally models the user-facing behaviour rather than pretending
        // to be an exact clone.
        
        // The model is rolling, not per-day-isolated:
        // - the index starts healthy at 10.0;
        // - each day's reliability events apply immediate damage;
        // - quiet days recover toward 10.0;
        // - recovery is proportional to the missing health, so it is faster after a bad
        //   day and slower as the score gets close to perfect again;
        // - daily damage is softened with a cap so one noisy day does not flatten the
        //   chart all the way to 1 unless it is genuinely severe.
        
        // This keeps the graph useful: spikes show reliability damage, and the following
        // days visibly heal if the system stays quiet.
        var days = new List<ReliabilityDay>(daysBack);
        double stabilityIndex = 10.0;

        const double RecoveryRate = 0.22;
        const double DailyDamageSoftCap = 7.0;

        for (var d = windowStart; d <= today; d = d.AddDays(1))
        {
            var events = dayMap[d];

            var rawPenalty = events.Sum(e => PenaltyFor(e.Kind, e.Summary));

            // Apply a soft cap to daily damage. Small penalties remain almost unchanged,
            // while very noisy days still hurt badly without making every spike identical.
            
            // Formula:
            //   capped = cap * (1 - e^(-raw / cap))
            
            // Examples with cap=7:
            //   raw 1  -> 0.9
            //   raw 3  -> 2.4
            //   raw 7  -> 4.4
            //   raw 14 -> 6.1
            var dailyDamage = DailyDamageSoftCap * (1.0 - Math.Exp(-rawPenalty / DailyDamageSoftCap));

            // Recover before applying today's damage. This makes a quiet day visibly heal,
            // while a bad day can still interrupt recovery and pull the score down.
            stabilityIndex += (10.0 - stabilityIndex) * RecoveryRate;
            stabilityIndex -= dailyDamage;

            stabilityIndex = Math.Clamp(stabilityIndex, 1.0, 10.0);

            days.Add(new ReliabilityDay
            {
                Date = d,
                StabilityIndex = Math.Round(stabilityIndex, 1),
                Events = [.. events
                    .GroupBy(e => new
                    {
                        e.Kind,
                        e.SourceName,
                        e.Summary,
                        Minute = new DateTimeOffset(
                            e.Timestamp.Year,
                            e.Timestamp.Month,
                            e.Timestamp.Day,
                            e.Timestamp.Hour,
                            e.Timestamp.Minute,
                            0,
                            e.Timestamp.Offset)
                    })
                    .Select(g => g.First())
                    .OrderByDescending(e => e.Timestamp)],
            });
        }

        // Attempt WMI cross-check for stability values; overwrite computed values
        // if Win32_ReliabilityStabilityMetrics has data (it's pre-computed by Windows).
        TryApplyWmiStabilityMetrics(days);

        return days;
    }

    private static unsafe void QueryChannel(
        EventSource source,
        DateOnly from,
        DateOnly to,
        Dictionary<DateOnly, List<ReliabilityEvent>> dayMap)
    {
        // Build time-bounded xpath query
        var startUtc = from.ToDateTime(TimeOnly.MinValue, DateTimeKind.Local).ToUniversalTime();
        var endUtc = to.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Local).ToUniversalTime();

        // EVT time format: YYYY-MM-DDTHH:MM:SS.000Z
        var startStr = startUtc.ToString("yyyy-MM-ddTHH:mm:ss.000Z", CultureInfo.InvariantCulture);
        var endStr = endUtc.ToString("yyyy-MM-ddTHH:mm:ss.000Z", CultureInfo.InvariantCulture);

        // Build the query and run it
        var query = $"{source.XPathFilter} and *[System[TimeCreated[@SystemTime>='{startStr}' and @SystemTime<='{endStr}']]]";

        var hQuery = EvtQuery(0, source.Channel, query, EvtQueryChannelPath | EvtQueryReverseDirection);
        if (hQuery == 0) 
            return;

        try
        {
            var buffer = new nint[64];
            uint returned = 0;

            // Interesting how this API is designed...
            fixed (nint* bufferPtr = buffer)
            {
                while (EvtNext(hQuery, (uint)buffer.Length, bufferPtr, uint.MaxValue, 0, &returned))
                {
                    for (var i = 0; i < returned; i++)
                    {
                        var hEvent = buffer[i];
                        if (hEvent == 0)
                            continue;

                        try
                        {
                            ProcessEvent(hEvent, source, dayMap);
                        }
                        finally
                        {
                            EvtClose(hEvent);
                        }
                    }
                }
            }
        }
        finally
        {
            EvtClose(hQuery);
        }
    }

    private static void ProcessEvent(
        nint hEvent,
        EventSource source,
        Dictionary<DateOnly, List<ReliabilityEvent>> dayMap)
    {
        var xml = RenderEventXml(hEvent);
        if (xml is null) 
            return;

        // Parse XML once and reuse the XDocument across timestamp, summary, formatting, and executable path extraction.
        try
        {
            var doc = XDocument.Parse(xml);
            XNamespace ns = "http://schemas.microsoft.com/win/2004/08/events/event";

            var systemEl = doc.Root?.Element(ns + "System");
            var timeStr = systemEl?.Element(ns + "TimeCreated")?.Attribute("SystemTime")?.Value;

            if (!DateTimeOffset.TryParse(timeStr, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var timestamp))
                return;

            var recordIdStr = systemEl?.Element(ns + "EventRecordID")?.Value;
            if (!ulong.TryParse(recordIdStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var recordId))
                recordId = 0;

            var (sourceName, summary) = source.SummaryBuilder(doc);

            var day = DateOnly.FromDateTime(timestamp.LocalDateTime);
            if (!dayMap.TryGetValue(day, out var events))
                return;

            events.Add(new ReliabilityEvent
            {
                SourceName = sourceName,
                Summary = summary,
                Kind = source.Kind,
                Timestamp = timestamp,
                RawXml = doc.ToString(SaveOptions.None),
                EventRecordId = recordId,
                Channel = source.Channel,
                ExecutablePath = ExtractExecutablePath(doc),
            });
        }
        catch
        {
            // Malformed XML or unexpected schema; skip the event.
        }
    }

    private static Dictionary<string, string> BuildNamedDataMap(List<XElement> dataElements)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var el in dataElements)
        {
            var name = el.Attribute("Name")?.Value;
            if (!string.IsNullOrWhiteSpace(name))
                map.TryAdd(name, el.Value);
        }
        return map;
    }

    private static (string source, string summary) BuildAppFaultSummary(XDocument doc, string statusText)
    {
        try
        {
            XNamespace ns = "http://schemas.microsoft.com/win/2004/08/events/event";
            var dataElements = doc.Root
                ?.Element(ns + "EventData")
                ?.Elements(ns + "Data")
                .ToList();

            if (dataElements is null || dataElements.Count == 0)
                return ("Application", statusText);

            var named = BuildNamedDataMap(dataElements);

            // Event 1000/1002 may have unnamed positional <Data> elements where index 0 is the faulting application name.
            var appName = GetNamed(named, "ApplicationName")
                ?? GetNamed(named, "AppName")
                ?? GetPositional(dataElements, 0);

            if (string.IsNullOrWhiteSpace(appName))
                return ("Application", statusText);

            return (CleanDisplayName(appName), statusText);
        }
        catch
        {
            return ("Application", statusText);
        }
    }

    public static async Task<ImageSource?> LoadIconAsync(string? executablePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
            return new BitmapImage(new Uri("ms-appx:///Assets/Glyphs/Program.ico"));

        if (!IconCache.TryGetValue(executablePath, out var cached))
        {
            await IconLoadGate.WaitAsync(cancellationToken).ConfigureAwait(true);
            try
            {
                if (!IconCache.TryGetValue(executablePath, out cached))
                {
                    cached = await Task.Run(() =>
                    {
                        var pixels = ExtractShellIconPixels(executablePath);
                        if (pixels is not null)
                            return new CachedIconEntry(pixels, null);

                        var logoPath = TryFindPackagedAppLogoPath(executablePath);
                        return new CachedIconEntry(null, logoPath);
                    }, cancellationToken).ConfigureAwait(true);

                    IconCache.TryAdd(executablePath, cached);
                }
            }
            finally
            {
                IconLoadGate.Release();
            }
        }

        if (cached.Pixels is not null)
            return CreateBitmapFromPixels(cached.Pixels);

        if (cached.LogoPath is not null)
            return new BitmapImage(new Uri(cached.LogoPath));

        return new BitmapImage(new Uri("ms-appx:///Assets/Glyphs/Program.ico"));
    }

    private static (string source, string summary) BuildProblemReportSummary(XDocument doc)
    {
        try
        {
            XNamespace ns = "http://schemas.microsoft.com/win/2004/08/events/event";

            var data = doc.Root
                ?.Element(ns + "EventData")
                ?.Elements(ns + "Data")
                .ToList();

            if (data is null || data.Count == 0)
                return ("Application", "Problem report generated");

            var named = BuildNamedDataMap(data);

            var appName =
                GetNamed(named, "ApplicationName")
                ?? GetNamed(named, "AppName")
                ?? GetNamed(named, "FriendlyEventName")
                ?? GetNamed(named, "P1")
                ?? GetPositional(data, 0)
                ?? "Application";

            appName = CleanDisplayName(appName);

            return (appName, "Problem report generated");
        }
        catch
        {
            return ("Application", "Problem report generated");
        }
    }

    private static string? GetNamed(Dictionary<string, string> data, string name)
    => data.TryGetValue(name, out var value) ? value : null;

    private static string? GetPositional(List<XElement> data, int index)
        => index >= 0 && index < data.Count ? data[index].Value : null;

    private static string CleanDisplayName(string value)
    {
        value = Path.GetFileNameWithoutExtension(value.Trim());

        if (value.Contains('\\', StringComparison.InvariantCultureIgnoreCase) || value.Contains('/', StringComparison.InvariantCultureIgnoreCase))
            value = Path.GetFileNameWithoutExtension(value);

        return value;
    }

    private static IconPixels? ExtractShellIconPixels(string path)
        => TryExtractWithExtractIconEx(path);

    private static string? TryFindPackagedAppLogoPath(string executablePath)
    {
        try
        {
            if (!executablePath.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase))
                return null;

            var manifestPath = FindPackageManifest(executablePath);
            if (manifestPath is null)
                return null;

            var packageRoot = Path.GetDirectoryName(manifestPath);
            if (packageRoot is null)
                return null;

            var relativeLogoPath = ReadLogoPathFromManifest(manifestPath);
            if (string.IsNullOrWhiteSpace(relativeLogoPath))
                return null;

            var baseLogoPath = Path.Combine(packageRoot, relativeLogoPath);
            return FindBestLogoVariant(baseLogoPath);
        }
        catch
        {
            return null;
        }
    }

    private static string? FindPackageManifest(string executablePath)
    {
        var directory = Path.GetDirectoryName(executablePath);

        while (!string.IsNullOrWhiteSpace(directory))
        {
            var manifestPath = Path.Combine(directory, "AppxManifest.xml");

            if (File.Exists(manifestPath))
                return manifestPath;

            directory = Path.GetDirectoryName(directory);
        }

        return null;
    }

    private static string? ReadLogoPathFromManifest(string manifestPath)
    {
        var doc = XDocument.Load(manifestPath);

        var visualElements = doc
            .Descendants()
            .FirstOrDefault(e => e.Name.LocalName == "VisualElements");

        if (visualElements is null)
            return null;

        string[] preferredAttributes = [
            "Square44x44Logo",
            "Square150x150Logo",
            "Logo",
            "SmallLogo",
        ];

        foreach (var attributeName in preferredAttributes)
        {
            var value = visualElements
                .Attributes()
                .FirstOrDefault(a => a.Name.LocalName == attributeName)
                ?.Value;

            if (!string.IsNullOrWhiteSpace(value))
                return value.Replace('/', Path.DirectorySeparatorChar);
        }

        return null;
    }

    private static string? FindBestLogoVariant(string baseLogoPath)
    {
        if (File.Exists(baseLogoPath))
            return baseLogoPath;

        var directory = Path.GetDirectoryName(baseLogoPath);
        var extension = Path.GetExtension(baseLogoPath);
        var nameWithoutExtension = Path.GetFileNameWithoutExtension(baseLogoPath);

        if (directory is null || string.IsNullOrWhiteSpace(extension))
            return null;

        if (!Directory.Exists(directory))
            return null;

        return Directory
            .EnumerateFiles(directory, $"{nameWithoutExtension}*{extension}")
            .OrderByDescending(ScoreLogoVariant)
            .FirstOrDefault();
    }

    private static int ScoreLogoVariant(string path)
    {
        var fileName = Path.GetFileName(path);

        if (fileName.Contains("targetsize-48", StringComparison.OrdinalIgnoreCase)) return 100;
        if (fileName.Contains("targetsize-44", StringComparison.OrdinalIgnoreCase)) return 95;
        if (fileName.Contains("targetsize-32", StringComparison.OrdinalIgnoreCase)) return 90;
        if (fileName.Contains("scale-200", StringComparison.OrdinalIgnoreCase)) return 80;
        if (fileName.Contains("scale-150", StringComparison.OrdinalIgnoreCase)) return 70;
        if (fileName.Contains("scale-100", StringComparison.OrdinalIgnoreCase)) return 60;

        return 10;
    }

    private static unsafe IconPixels? TryExtractWithExtractIconEx(string path)
    {
        HICON smallIcon = default;

        fixed (char* pathPtr = path)
        {
            var count = ExtractIconExW(
                pathPtr,
                0,
                null,
                &smallIcon,
                1);

            if (count == 0 || smallIcon == 0)
                return null;
        }

        try
        {
            return HIconToPixels(smallIcon);
        }
        finally
        {
            DestroyIcon(smallIcon);
        }
    }

    private static unsafe IconPixels? HIconToPixels(nint hIcon)
    {
        ICONINFO iconInfo;

        if (!GetIconInfo((HICON)hIcon, &iconInfo))
            return null;

        try
        {
            var bmp = new BITMAP();

            if (GetObjectW(new((void*)iconInfo.hbmColor), sizeof(BITMAP), &bmp) == 0)
                return null;

            var width = bmp.bmWidth;
            var height = bmp.bmHeight;
            var stride = checked(width * 4);

            var pixels = new byte[checked(stride * height)];

            var bmi = new BITMAPINFO();
            bmi.bmiHeader.biSize = (uint)sizeof(BITMAPINFOHEADER);
            bmi.bmiHeader.biWidth = width;
            bmi.bmiHeader.biHeight = -height;
            bmi.bmiHeader.biPlanes = 1;
            bmi.bmiHeader.biBitCount = 32;
            bmi.bmiHeader.biCompression = BI_RGB;

            var hdc = GetDC(HWND.NULL);
            byte[]? maskPixels = null;

            try
            {
                fixed (byte* pixelsPtr = pixels)
                {
                    if (GetDIBits(
                        hdc,
                        new((void*)iconInfo.hbmColor),
                        0,
                        (uint)height,
                        pixelsPtr,
                        &bmi,
                        DIB_RGB_COLORS) == 0)
                    {
                        return null;
                    }
                }

                bool hasAlpha = false;
                for (var i = 3; i < pixels.Length; i += 4)
                {
                    if (pixels[i] != 0)
                    {
                        hasAlpha = true;
                        break;
                    }
                }

                if (!hasAlpha && iconInfo.hbmMask != 0)
                {
                    maskPixels = new byte[pixels.Length];
                    fixed (byte* maskPtr = maskPixels)
                    {
                        if (GetDIBits(
                            hdc,
                            new((void*)iconInfo.hbmMask),
                            0,
                            (uint)height,
                            maskPtr,
                            &bmi,
                            DIB_RGB_COLORS) == 0)
                        {
                            maskPixels = null;
                        }
                    }
                }

                var span = pixels.AsSpan();
                if (hasAlpha)
                {
                    // Premultiply alpha for WinUI WriteableBitmap (BGRA8 premultiplied).
                    for (var i = 0; i < span.Length; i += 4)
                    {
                        byte a = span[i + 3];
                        if (a == 0)
                        {
                            span[i] = 0;
                            span[i + 1] = 0;
                            span[i + 2] = 0;
                        }
                        else if (a < 255)
                        {
                            span[i] = (byte)(span[i] * a / 255);
                            span[i + 1] = (byte)(span[i + 1] * a / 255);
                            span[i + 2] = (byte)(span[i + 2] * a / 255);
                        }
                    }
                }
                else if (maskPixels != null)
                {
                    // Legacy mask icons: mask pixel == 0x00 means opaque foreground, non-zero means transparent background.
                    for (var i = 0; i < span.Length; i += 4)
                    {
                        if (maskPixels[i] == 0)
                        {
                            span[i + 3] = 255;
                        }
                        else
                        {
                            span[i] = 0;
                            span[i + 1] = 0;
                            span[i + 2] = 0;
                            span[i + 3] = 0;
                        }
                    }
                }
                else
                {
                    for (var i = 3; i < span.Length; i += 4)
                        span[i] = 255;
                }
            }
            finally
            {
                _ = ReleaseDC(HWND.NULL, hdc);
            }

            return new IconPixels(pixels, width, height);
        }
        finally
        {
            if (iconInfo.hbmColor != 0)
                DeleteObject(new((void*)iconInfo.hbmColor));

            if (iconInfo.hbmMask != 0)
                DeleteObject(new((void*)iconInfo.hbmMask));
        }
    }

    private static WriteableBitmap CreateBitmapFromPixels(IconPixels pixels)
    {
        var bitmap = new WriteableBitmap(pixels.Width, pixels.Height);

        using (var stream = bitmap.PixelBuffer.AsStream())
            stream.Write(pixels.Bgra, 0, pixels.Bgra.Length);

        bitmap.Invalidate();
        return bitmap;
    }

    private static (string source, string summary) BuildUpdateSummary(XDocument doc, bool failed)
    {
        try
        {
            XNamespace ns = "http://schemas.microsoft.com/win/2004/08/events/event";
            var dataElements = doc.Root
                ?.Element(ns + "EventData")
                ?.Elements(ns + "Data")
                .ToList();

            var named = dataElements is not null ? BuildNamedDataMap(dataElements) : null;

            // The update title is typically in "updateTitle" or param1
            var title = (named is not null ? GetNamed(named, "updateTitle") ?? GetNamed(named, "param1") : null)
                ?? (dataElements is not null ? GetPositional(dataElements, 0) : null)
                ?? "Windows Update";

            var summary = failed ? "Failed Windows Update" : "Successful Windows Update";
            return (title, summary);
        }
        catch
        {
            return ("Windows Update", failed ? "Failed Windows Update" : "Successful Windows Update");
        }
    }

    private static (string source, string summary) BuildLogonSummary(XDocument doc)
    {
        try
        {
            XNamespace ns = "http://schemas.microsoft.com/win/2004/08/events/event";
            var eventId = doc.Root
                ?.Element(ns + "System")
                ?.Element(ns + "EventID")
                ?.Value;

            var summary = eventId == "7001" ? "User logged on" : "User logged off";
            return ("Windows Logon", summary);
        }
        catch
        {
            return ("Windows Logon", "Logon event");
        }
    }

    private static string? ExtractExecutablePath(XDocument doc)
    {
        try
        {
            XNamespace ns = "http://schemas.microsoft.com/win/2004/08/events/event";

            var dataElements = doc.Root
                ?.Element(ns + "EventData")
                ?.Elements(ns + "Data")
                .ToList();

            if (dataElements is null || dataElements.Count == 0)
                return null;

            var namedData = BuildNamedDataMap(dataElements);

            var candidates = new[]
            {
                GetNamed(namedData, "ApplicationPath"),
                GetNamed(namedData, "FaultingApplicationPath"),
                GetNamed(namedData, "FaultingModulePath"),
                GetNamed(namedData, "ExceptionModule"),
                GetNamed(namedData, "AppPath"),
                GetNamed(namedData, "Path"),

                // Common positional guesses for Application Error / WER events.
                GetPositional(dataElements, 1),
                GetPositional(dataElements, 6),
                GetPositional(dataElements, 10),
            };

            foreach (var candidate in candidates)
            {
                var path = NormalizeExecutableCandidate(candidate);
                if (path is not null)
                    return path;
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    private static string? NormalizeExecutableCandidate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        value = value.Trim();

        if (!value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return null;

        if (Path.IsPathRooted(value) && File.Exists(value))
            return value;

        return null;
    }

    private static void TryApplyWmiStabilityMetrics(List<ReliabilityDay> days)
    {
        try
        {
            // Win32_ReliabilityStabilityMetrics has: TimeGenerated (datetime), SystemStabilityIndex (real)
            var wmiData = new Dictionary<DateOnly, double>();

            WmiConnection.Shared.ExecuteWmiQuery(
                "SELECT TimeGenerated, SystemStabilityIndex FROM Win32_ReliabilityStabilityMetrics",
                obj =>
                {
                    unsafe
                    {
                        var timeStr = WmiConnection.GetString((TerraFX.Interop.Windows.IWbemClassObject*)obj, "TimeGenerated");
                        var index = WmiConnection.GetDouble((TerraFX.Interop.Windows.IWbemClassObject*)obj, "SystemStabilityIndex");

                        // WMI datetime format: yyyyMMddHHmmss.ffffff+offset
                        if (timeStr is not null && TryParseWmiDate(timeStr, out var date))
                            wmiData[date] = Math.Clamp(index, 1.0, 10.0);
                    }
                });

            // Overlay WMI values where available
            foreach (var day in days)
            {
                if (wmiData.TryGetValue(day.Date, out var wmiIndex))
                    day.StabilityIndex = Math.Round(wmiIndex, 1);
            }
        }
        catch
        {
            // WMI unavailable (e.g. service stopped) — computed values remain.
        }
    }

    private static bool TryParseWmiDate(string wmiDate, out DateOnly result)
    {
        // Format: "20260605120000.000000+060"
        result = default;
        if (wmiDate.Length < 8) return false;

        return DateOnly.TryParseExact(
            wmiDate.AsSpan(0, 8),
            "yyyyMMdd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out result);
    }

    private const uint EvtQueryChannelPath = 0x1;
    private const uint EvtQueryReverseDirection = 0x200;
    private const uint EvtRenderEventXml = 1;

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("wevtapi.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    internal static partial nint EvtQuery(
        nint session,
        string path,
        string query,
        uint flags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("wevtapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal unsafe static partial bool EvtNext(
        nint resultSet,
        uint eventArraySize,
        nint* eventArray,
        uint timeout,
        uint flags,
        uint* returned);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("wevtapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal unsafe static partial bool EvtRender(
        nint context,
        nint fragment,
        uint flags,
        uint bufferSize,
        char* buffer,
        uint* bufferUsed,
        uint* propertyCount);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("wevtapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool EvtClose(nint @object);

    private static unsafe string? RenderEventXml(nint hEvent)
    {
        const int ErrorInsufficientBuffer = 122;
        const uint InitialSizeBytes = 4096;

        var buffer = new char[InitialSizeBytes / sizeof(char)];
        uint used;

        fixed (char* pBuffer = buffer)
        {
            if (EvtRender(0, hEvent, EvtRenderEventXml,
                InitialSizeBytes, pBuffer, &used, null))
            {
                return Utf16BufferToString(buffer, used);
            }

            if (Marshal.GetLastPInvokeError() != ErrorInsufficientBuffer)
                return null;
        }

        var retryBuffer = new char[checked((int)(
            (used + sizeof(char) - 1) / sizeof(char)))];

        fixed (char* pRetryBuffer = retryBuffer)
        {
            return EvtRender(0, hEvent, EvtRenderEventXml,
                used, pRetryBuffer, &used, null)
                ? Utf16BufferToString(retryBuffer, used)
                : null;
        }
    }

    private static string Utf16BufferToString(char[] buffer, uint usedBytes)
    {
        var charCount = checked((int)(usedBytes / sizeof(char)));

        if (charCount > 0 && buffer[charCount - 1] == '\0')
            charCount--;

        return new string(buffer, 0, charCount);
    }

    private const uint BI_RGB = 0;
    private const uint DIB_RGB_COLORS = 0;

    private sealed record IconPixels(byte[] Bgra, int Width, int Height);

    private sealed record CachedIconEntry(IconPixels? Pixels, string? LogoPath);

    private sealed record EventSource(
        string Channel,
        string XPathFilter,
        ReliabilityEventKind Kind,
        Func<XDocument, (string SourceName, string Summary)> SummaryBuilder);
}