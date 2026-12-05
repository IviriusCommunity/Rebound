using System.Globalization;
using System.Text;

namespace Rebound.Core.IPC;

public readonly record struct LegacyLaunchResult(Guid RequestId, int ErrorCode)
{
    public bool Succeeded => ErrorCode == 0;
    public bool RequiresElevation => ErrorCode == 740;
}

/// <summary>Only request IDs and error codes are returned by the host, never retry commands.</summary>
public static class LegacyLaunchProtocol
{
    public static string EncodeRequest(Guid id, LegacyLaunchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return $"LAUNCH2:{id:N}:{Convert.ToBase64String(Encoding.UTF8.GetBytes(request.ExecutablePath))}:{Convert.ToBase64String(Encoding.UTF8.GetBytes(request.Arguments))}";
    }

    public static Guid? GetRequestId(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        string[] fields = message.Split(':', 4);
        return fields.Length >= 2 && fields[0] == "LAUNCH2" && Guid.TryParseExact(fields[1], "N", out var id) && id != Guid.Empty
            ? id : null;
    }

    public static bool TryParseRequest(string message, out Guid? id, out LegacyLaunchRequest? request)
    {
        ArgumentNullException.ThrowIfNull(message);
        id = GetRequestId(message);
        request = null;
        if (!message.StartsWith("LAUNCH2:", StringComparison.Ordinal))
            return LegacyLaunchRequest.TryParse(message, out request);
        string[] fields = message.Split(':');
        if (id is null || fields.Length != 4 || message.Length > 65536) return false;
        try
        {
            var utf8 = new UTF8Encoding(false, true);
            return LegacyLaunchRequest.TryCreate(utf8.GetString(Convert.FromBase64String(fields[2])),
                utf8.GetString(Convert.FromBase64String(fields[3])), out request);
        }
        catch (Exception ex) when (ex is FormatException or DecoderFallbackException) { return false; }
    }

    public static string EncodeResponse(LegacyLaunchResult result) =>
        $"LAUNCH_RESULT:{result.RequestId:N}:{result.ErrorCode.ToString(CultureInfo.InvariantCulture)}";

    public static bool TryParseResponse(string message, out LegacyLaunchResult result)
    {
        ArgumentNullException.ThrowIfNull(message);
        result = default;
        string[] fields = message.Split(':');
        if (fields.Length != 3 || fields[0] != "LAUNCH_RESULT" ||
            !Guid.TryParseExact(fields[1], "N", out var id) || id == Guid.Empty ||
            !int.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out int code)) return false;
        result = new(id, code);
        return true;
    }
}
