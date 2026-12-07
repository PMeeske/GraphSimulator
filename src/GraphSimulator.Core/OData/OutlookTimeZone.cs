using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using GraphSimulator.Core.Abstractions;
using GraphSimulator.Core.Serialization;

namespace GraphSimulator.Core.OData;

/// <summary>
/// <c>Prefer: outlook.timezone="Pacific Standard Time"</c>: Outlook resources return their <c>dateTimeTimeZone</c>
/// values (event start/end, reminders, flag dates) in the requested zone instead of UTC, and the response confirms the
/// preference with <c>Preference-Applied</c>. Windows and IANA zone names are accepted; an unknown zone is ignored.
/// </summary>
public static partial class OutlookTimeZone
{
    private const string Format = "yyyy-MM-dd'T'HH:mm:ss.fffffff";

    /// <summary>The zone requested by the caller, if it names a known time zone.</summary>
    public static (string Name, TimeZoneInfo Zone)? Preferred(OperationContext operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        if (!operation.Headers.TryGetValue("Prefer", out var prefer) || PreferPattern().Match(prefer) is not { Success: true } match)
        {
            return null;
        }

        var name = match.Groups["zone"].Value.Trim();
        return Find(name) is { } zone ? (name, zone) : null;
    }

    /// <summary>Converts every <c>{ dateTime, timeZone }</c> object under <paramref name="node"/> in place.</summary>
    public static void Convert(JsonNode? node, (string Name, TimeZoneInfo Zone) target)
    {
        switch (node)
        {
            case JsonObject obj when obj.Count == 2 && GraphJson.AsString(obj["dateTime"]) is { } text && GraphJson.AsString(obj["timeZone"]) is { } zoneName:
                if (Find(zoneName) is { } source &&
                    DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var value))
                {
                    var converted = TimeZoneInfo.ConvertTime(DateTime.SpecifyKind(value, DateTimeKind.Unspecified), source, target.Zone);
                    obj["dateTime"] = converted.ToString(Format, CultureInfo.InvariantCulture);
                    obj["timeZone"] = target.Name;
                }

                break;
            case JsonObject obj:
                foreach (var (_, child) in obj.ToList())
                {
                    Convert(child, target);
                }

                break;
            case JsonArray array:
                foreach (var child in array)
                {
                    Convert(child, target);
                }

                break;
        }
    }

    /// <summary>Adds <c>Preference-Applied</c> when the caller's time zone preference was honoured.</summary>
    public static GraphResult Applied(OperationContext operation, GraphResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return Preferred(operation) is { } zone && result.IsSuccess
            ? result.WithHeader("Preference-Applied", $"outlook.timezone=\"{zone.Name}\"")
            : result;
    }

    private static TimeZoneInfo? Find(string name)
    {
        if (name.Equals("UTC", StringComparison.OrdinalIgnoreCase) || name.Equals("tzone://Microsoft/Utc", StringComparison.OrdinalIgnoreCase))
        {
            return TimeZoneInfo.Utc;
        }

        if (TimeZoneInfo.TryFindSystemTimeZoneById(name, out var zone))
        {
            return zone;
        }

        return TimeZoneInfo.TryConvertWindowsIdToIanaId(name, out var iana) && TimeZoneInfo.TryFindSystemTimeZoneById(iana, out zone)
            ? zone
            : null;
    }

    [GeneratedRegex("""outlook\.timezone\s*=\s*"?(?<zone>[^",;]+)"?""", RegexOptions.IgnoreCase)]
    private static partial Regex PreferPattern();
}
