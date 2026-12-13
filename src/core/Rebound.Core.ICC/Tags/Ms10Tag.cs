// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using System.Globalization;
using System.Text;

namespace Rebound.Core.ICC.Tags;

public static class Ms10Tag
{
    private static readonly byte[] _campBytes = EncodeUtf16WithBom(BuildCampXml());
    private static readonly byte[] _gmmpBytes = EncodeUtf16WithBom(BuildGmmpXml());

    public static byte[] Build(
        string title, string description,
        double gamma,
        double redGain, double greenGain, double blueGain,
        double brightness, DateTime now)
        => Build(title, description, gamma, gamma, gamma, redGain, greenGain, blueGain, brightness, now);

    public static byte[] Build(
        string title, string description,
        double redGamma, double greenGamma, double blueGamma,
        double redGain, double greenGain, double blueGain,
        double brightness, DateTime now)
    {
        var dmpXml = BuildDmpXml(title, description, redGamma, greenGamma, blueGamma, redGain, greenGain, blueGain, brightness, now);
        var dmpBytes = EncodeUtf16WithBom(dmpXml);

        const int HEADER_SIZE = 32;
        var dmpOffset = (uint)HEADER_SIZE;
        var campOffset = dmpOffset + (uint)dmpBytes.Length;
        var gmmpOffset = campOffset + (uint)_campBytes.Length;
        var totalSize = (int)(gmmpOffset + (uint)_gmmpBytes.Length);

        var buf = new byte[totalSize];
        var pos = 0;

        void W32(uint v)
        {
            buf[pos++] = (byte)(v >> 24); buf[pos++] = (byte)(v >> 16);
            buf[pos++] = (byte)(v >> 8); buf[pos++] = (byte)v;
        }

        W32(0x4D533130);                // 'MS10'
        W32(0);                         // reserved
        W32(dmpOffset);
        W32((uint)dmpBytes.Length);
        W32(campOffset);
        W32((uint)_campBytes.Length);
        W32(gmmpOffset);
        W32((uint)_gmmpBytes.Length);

        Array.Copy(dmpBytes, 0, buf, (int)dmpOffset, dmpBytes.Length);
        Array.Copy(_campBytes, 0, buf, (int)campOffset, _campBytes.Length);
        Array.Copy(_gmmpBytes, 0, buf, (int)gmmpOffset, _gmmpBytes.Length);

        return buf;
    }

    private static byte[] EncodeUtf16WithBom(string xml)
    {
        var byteCount = Encoding.Unicode.GetByteCount(xml);
        var bytes = new byte[2 + byteCount];
        bytes[0] = 0xFF;
        bytes[1] = 0xFE;
        Encoding.Unicode.GetBytes(xml, 0, xml.Length, bytes, 2);
        return bytes;
    }

    private static string BuildDmpXml(
        string title, string description,
        double redGamma, double greenGamma, double blueGamma,
        double redGain, double greenGain, double blueGain,
        double brightness, DateTime now)
    {
        var timestamp = now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);

        var rGammaStr = redGamma.ToString("F6", CultureInfo.InvariantCulture);
        var gGammaStr = greenGamma.ToString("F6", CultureInfo.InvariantCulture);
        var bGammaStr = blueGamma.ToString("F6", CultureInfo.InvariantCulture);
        var avgGammaStr = ((redGamma + greenGamma + blueGamma) / 3.0).ToString("F6", CultureInfo.InvariantCulture);
        var bStr = brightness.ToString("F6", CultureInfo.InvariantCulture);
        var rGStr = redGain.ToString("F6", CultureInfo.InvariantCulture);
        var gGStr = greenGain.ToString("F6", CultureInfo.InvariantCulture);
        var bGStr = blueGain.ToString("F6", CultureInfo.InvariantCulture);

        return $@"<?xml version=""1.0"" encoding=""utf-16""?>
<cdm:ColorDeviceModel xmlns:cdm=""http://schemas.microsoft.com/windows/2005/02/color/ColorDeviceModel"" xmlns:cal=""http://schemas.microsoft.com/windows/2007/11/color/Calibration"" xmlns:wcs=""http://schemas.microsoft.com/windows/2005/02/color/WcsCommonProfileTypes"" xmlns:mc=""http://schemas.openxmlformats.org/markup-compatibility/2006"">
	<cdm:ProfileName>
		<wcs:Text xml:lang=""en-US"">{EscapeXml(title)}</wcs:Text>
	</cdm:ProfileName>
	<cdm:Description>
		<wcs:Text xml:lang=""en-US"">{EscapeXml(description)}</wcs:Text>
	</cdm:Description>
	<cdm:Author>
		<wcs:Text xml:lang=""en-US"">Ivirius Community</wcs:Text>
	</cdm:Author>
	<cdm:MeasurementConditions>
		<cdm:ColorSpace>CIEXYZ</cdm:ColorSpace>
		<cdm:WhitePointName>D65</cdm:WhitePointName>
	</cdm:MeasurementConditions>
	<cdm:SelfLuminous>true</cdm:SelfLuminous>
	<cdm:MaxColorant>1.0</cdm:MaxColorant>
	<cdm:MinColorant>0.0</cdm:MinColorant>
	<cdm:RGBVirtualDevice>
		<cdm:MeasurementData TimeStamp=""{timestamp}"">
			<cdm:MaxColorantUsed>1.0</cdm:MaxColorantUsed>
			<cdm:MinColorantUsed>0.0</cdm:MinColorantUsed>
			<cdm:WhitePrimary X=""95.05"" Y=""100.00"" Z=""108.90""/>
			<cdm:RedPrimary X=""41.24"" Y=""21.26"" Z=""1.93""/>
			<cdm:GreenPrimary X=""35.76"" Y=""71.52"" Z=""11.92""/>
			<cdm:BluePrimary X=""18.05"" Y=""7.22"" Z=""95.05""/>
			<cdm:BlackPrimary X=""0"" Y=""0"" Z=""0""/>
			<cdm:GammaOffsetGainLinearGain Gamma=""{avgGammaStr}"" Offset=""{bStr}"" Gain=""1.000000"" LinearGain=""12.92"" TransitionPoint=""0.04045""/>
		</cdm:MeasurementData>
	</cdm:RGBVirtualDevice>
	<cdm:Calibration>
		<cal:AdapterGammaConfiguration>
			<cal:ParameterizedCurves>
				<wcs:RedTRC Gamma=""{rGammaStr}"" Gain=""{rGStr}"" Offset1=""{bStr}""/>
				<wcs:GreenTRC Gamma=""{gGammaStr}"" Gain=""{gGStr}"" Offset1=""{bStr}""/>
				<wcs:BlueTRC Gamma=""{bGammaStr}"" Gain=""{bGStr}"" Offset1=""{bStr}""/>
			</cal:ParameterizedCurves>
		</cal:AdapterGammaConfiguration>
	</cdm:Calibration>
</cdm:ColorDeviceModel>";
    }

    private static string EscapeXml(string s) => s
        .Replace("&", "&amp;", StringComparison.Ordinal)
        .Replace("<", "&lt;", StringComparison.Ordinal)
        .Replace(">", "&gt;", StringComparison.Ordinal)
        .Replace("\"", "&quot;", StringComparison.Ordinal);

    private static string BuildCampXml() => @"<?xml version=""1.0"" encoding=""utf-16""?>
<cam:ColorAppearanceModel ID=""http://schemas.microsoft.com/windows/2005/02/color/D65.camp"" xmlns:cam=""http://schemas.microsoft.com/windows/2005/02/color/ColorAppearanceModel"" xmlns:wcs=""http://schemas.microsoft.com/windows/2005/02/color/WcsCommonProfileTypes"" xmlns:xs=""http://www.w3.org/2001/XMLSchema-instance"">
	<cam:ProfileName>
		<wcs:Text xml:lang=""en-US"">WCS profile for sRGB viewing conditions</wcs:Text>
	</cam:ProfileName>
	<cam:Description>
		<wcs:Text xml:lang=""en-US"">Default profile for a sRGB monitor in standard viewing conditions</wcs:Text>
	</cam:Description>
	<cam:Author>
		<wcs:Text xml:lang=""en-US"">Microsoft Corporation</wcs:Text>
	</cam:Author>
	<cam:ViewingConditions>
		<cam:WhitePointName>D65</cam:WhitePointName>
		<cam:Background X=""19.0"" Y=""20.0"" Z=""21.78""/>
		<cam:Surround>Average</cam:Surround>
		<cam:LuminanceOfAdaptingField>16.0</cam:LuminanceOfAdaptingField>
		<cam:DegreeOfAdaptation>1</cam:DegreeOfAdaptation>
	</cam:ViewingConditions>
</cam:ColorAppearanceModel>";

    private static string BuildGmmpXml() => @"<?xml version=""1.0"" encoding=""utf-16""?>
<gmm:GamutMapModel ID=""http://schemas.microsoft.com/windows/2005/02/color/MediaSim.gmmp"" xmlns:gmm=""http://schemas.microsoft.com/windows/2005/02/color/GamutMapModel"" xmlns:wcs=""http://schemas.microsoft.com/windows/2005/02/color/WcsCommonProfileTypes"" xmlns:xs=""http://www.w3.org/2001/XMLSchema-instance"">
	<gmm:ProfileName>
		<wcs:Text xml:lang=""en-US"">Proofing - simulate paper/media color</wcs:Text>
	</gmm:ProfileName>
	<gmm:Description>
		<wcs:Text xml:lang=""en-US"">Appropriate for ICC absolute colorimetric rendering intent workflows</wcs:Text>
	</gmm:Description>
	<gmm:Author>
		<wcs:Text xml:lang=""en-US"">Microsoft Corporation</wcs:Text>
	</gmm:Author>
	<gmm:DefaultBaselineGamutMapModel>HPMinCD_Absolute</gmm:DefaultBaselineGamutMapModel>
</gmm:GamutMapModel>";
}