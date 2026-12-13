// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Rebound.Core.ICC.Display;

public static class DisplayProfile
{
    /// <summary>
    /// Retrieves the path to the current color profile.
    /// </summary>
    public static unsafe string? GetCurrentProfilePath()
    {
        using var process = Process.GetCurrentProcess();
        var handle = new HWND((void*)process.MainWindowHandle);
        var hDC = GetDC(handle);
        if (hDC == HDC.NULL) return null;
        try
        {
            uint size = 260;
            var buffer = new char[size];
            fixed (char* pBuffer = buffer)
            {
                if (GetICMProfileW(hDC, &size, pBuffer) != BOOL.FALSE)
                    return new string(pBuffer);
            }

            if (size <= (uint)buffer.Length || size > 32768)
                return null;

            buffer = new char[size];
            fixed (char* pBuffer = buffer)
            {
                return GetICMProfileW(hDC, &size, pBuffer) != BOOL.FALSE
                    ? new string(pBuffer)
                    : null;
            }
        }
        finally { _ = ReleaseDC(handle, hDC); }
    }

    /// <summary>
    /// Retrieves calibration values (Gamma, Red Gain, Green Gain, Blue Gain) for the given color profile.
    /// </summary>
    /// <param name="profilePath">The location on disk of the color profile.</param>
    public static (double gamma, double redGain, double greenGain, double blueGain)? ReadCalibrationValues(string profilePath)
    {
        if (string.IsNullOrWhiteSpace(profilePath) || !File.Exists(profilePath))
            return null;

        var bytes = File.ReadAllBytes(profilePath);
        return ReadMs10ValuesFromBytes(bytes);
    }

    private static unsafe (double gamma, double redGain, double greenGain, double blueGain)? ReadMs10ValuesFromBytes(byte[] bytes)
    {
        var fileLen = (ulong)bytes.Length;
        if (fileLen < 132UL) return null;

        fixed (byte* data = bytes)
        {
            ulong tagCount = ReadU32(data + 128);
            for (ulong i = 0; i < tagCount; i++)
            {
                ulong entryBase = 132UL + i * 12UL;
                if (entryBase > fileLen || fileLen - entryBase < 12UL) break;

                uint sig = ReadU32(data + entryBase);
                ulong offset = ReadU32(data + entryBase + 4);
                ulong size = ReadU32(data + entryBase + 8);

                if (sig != 0x4D533030) continue; // 'MS00' tag
                if (size < 32UL || offset > fileLen || size > fileLen - offset) return null;
                if (ReadU32(data + offset) != 0x4D533130) return null;

                ulong dmpOffset = ReadU32(data + offset + 8);
                ulong dmpSize = ReadU32(data + offset + 12);
                if (dmpSize < 2UL || dmpOffset < 32UL || dmpOffset > size || dmpSize > size - dmpOffset) return null;

                ulong dmpStart = offset + dmpOffset;
                ulong startOff = (data[dmpStart] == 0xFF && data[dmpStart + 1] == 0xFE) ? 2UL : 0UL;
                ulong xmlByteLength = dmpSize - startOff;
                if (xmlByteLength < 2UL || xmlByteLength > int.MaxValue) return null;

                var xml = new string((char*)(data + dmpStart + startOff), 0, (int)(xmlByteLength / 2UL));

                XDocument doc;
                try
                {
                    var readerSettings = new XmlReaderSettings
                    {
                        DtdProcessing = System.Xml.DtdProcessing.Prohibit,
                        XmlResolver = null
                    };
                    using var stringReader = new StringReader(xml);
                    using var xmlReader = XmlReader.Create(stringReader, readerSettings);
                    doc = XDocument.Load(xmlReader);
                }
                catch (XmlException)
                {
                    return null;
                }

                XNamespace wcsNs = "http://schemas.microsoft.com/windows/2005/02/color/WcsCommonProfileTypes";

                var redTrc = doc.Descendants(wcsNs + "RedTRC").FirstOrDefault();
                var greenTrc = doc.Descendants(wcsNs + "GreenTRC").FirstOrDefault();
                var blueTrc = doc.Descendants(wcsNs + "BlueTRC").FirstOrDefault();

                if (redTrc == null || greenTrc == null || blueTrc == null) return null;

                var gammaStr = redTrc.Attribute("Gamma")?.Value;
                var redGainStr = redTrc.Attribute("Gain")?.Value;
                var greenGainStr = greenTrc.Attribute("Gain")?.Value;
                var blueGainStr = blueTrc.Attribute("Gain")?.Value;

                if (gammaStr is null || redGainStr is null || greenGainStr is null || blueGainStr is null)
                    return null;

                var culture = CultureInfo.InvariantCulture;
                if (!double.TryParse(gammaStr, NumberStyles.Float, culture, out var gamma) ||
                    !double.TryParse(redGainStr, NumberStyles.Float, culture, out var redGain) ||
                    !double.TryParse(greenGainStr, NumberStyles.Float, culture, out var greenGain) ||
                    !double.TryParse(blueGainStr, NumberStyles.Float, culture, out var blueGain))
                {
                    return null;
                }

                return (gamma, redGain, greenGain, blueGain);
            }
        }

        return null;
    }

    private static unsafe uint ReadU32(byte* p) => ((uint)p[0] << 24) | ((uint)p[1] << 16) | ((uint)p[2] << 8) | p[3];
}