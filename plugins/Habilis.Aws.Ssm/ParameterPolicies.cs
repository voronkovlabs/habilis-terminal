using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Habilis.Aws.Ssm;

/// <summary>
/// Parameter policies (advanced parameters only), as the console offers them: an expiration time, a notification some
/// time before it, and a notification when the parameter has not changed for some time. Text in the form, JSON for AWS.
/// </summary>
internal static partial class ParameterPolicies
{
    public const string Expiration = "Expiration";
    public const string ExpirationNotification = "ExpirationNotification";
    public const string NoChangeNotification = "NoChangeNotification";

    /// <summary>The three form texts: "2026-12-31 18:00" (UTC), "15 days", "30 days"; empty where there is no policy.</summary>
    public static (string Expiration, string NotifyBefore, string NotifyUnchanged) ToForm(IEnumerable<ParameterPolicy> policies)
    {
        string expiration = string.Empty, before = string.Empty, after = string.Empty;
        foreach (var policy in policies)
        {
            JsonObject? attributes;
            try
            {
                attributes = JsonNode.Parse(policy.Text)?["Attributes"] as JsonObject;
            }
            catch (JsonException)
            {
                continue;
            }

            if (attributes is null)
            {
                continue;
            }

            switch (policy.Type)
            {
                case Expiration when Text(attributes, "Timestamp") is { } stamp
                    && DateTime.TryParse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var time):
                    expiration = time.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                    break;
                case ExpirationNotification:
                    before = Duration(Text(attributes, "Before"), Text(attributes, "Unit"));
                    break;
                case NoChangeNotification:
                    after = Duration(Text(attributes, "After"), Text(attributes, "Unit"));
                    break;
            }
        }

        return (expiration, before, after);
    }

    /// <summary>
    /// The policies JSON for the form's texts; "[]" when all are blank. Throws <see cref="FormatException"/> with a
    /// message for the user when a text cannot be read.
    /// </summary>
    public static string ToJson(string expiration, string notifyBefore, string notifyUnchanged, DateTime nowUtc)
    {
        var policies = new JsonArray();
        if (!string.IsNullOrWhiteSpace(expiration))
        {
            if (!DateTime.TryParse(expiration.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var time))
            {
                throw new FormatException("Expiration: type a date and time in UTC, e.g. 2026-12-31 18:00.");
            }

            if (time <= nowUtc)
            {
                throw new FormatException("Expiration: the time must be in the future.");
            }

            policies.Add(Policy(Expiration, new JsonObject { ["Timestamp"] = time.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture) }));
        }

        if (!string.IsNullOrWhiteSpace(notifyBefore))
        {
            if (string.IsNullOrWhiteSpace(expiration))
            {
                throw new FormatException("Notify before expiration needs an expiration time.");
            }

            var (number, unit) = ParseDuration(notifyBefore, "Notify before expiration");
            policies.Add(Policy(ExpirationNotification, new JsonObject { ["Before"] = number, ["Unit"] = unit }));
        }

        if (!string.IsNullOrWhiteSpace(notifyUnchanged))
        {
            var (number, unit) = ParseDuration(notifyUnchanged, "Notify if unchanged for");
            policies.Add(Policy(NoChangeNotification, new JsonObject { ["After"] = number, ["Unit"] = unit }));
        }

        return policies.ToJsonString();
    }

    /// <summary>"15 days", "15d", "6 hours", "6 h" → ("15", "Days"), ("6", "Hours").</summary>
    internal static (string Number, string Unit) ParseDuration(string text, string label)
    {
        var match = DurationPattern().Match(text.Trim());
        if (!match.Success || !int.TryParse(match.Groups["n"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n < 1)
        {
            throw new FormatException($"{label}: type a number of days or hours, e.g. 15 days or 6 hours.");
        }

        var unit = match.Groups["u"].Value.StartsWith('h') || match.Groups["u"].Value.StartsWith('H') ? "Hours" : "Days";
        return (n.ToString(CultureInfo.InvariantCulture), unit);
    }

    private static string Duration(string? number, string? unit) =>
        number is null ? string.Empty : $"{number} {(string.Equals(unit, "Hours", StringComparison.OrdinalIgnoreCase) ? "hours" : "days")}";

    private static JsonObject Policy(string type, JsonObject attributes) => new() { ["Type"] = type, ["Version"] = "1.0", ["Attributes"] = attributes };

    private static string? Text(JsonObject attributes, string key) => attributes[key] switch
    {
        JsonValue value when value.TryGetValue(out string? text) => text,
        JsonValue value when value.TryGetValue(out long number) => number.ToString(CultureInfo.InvariantCulture),
        _ => null,
    };

    [GeneratedRegex(@"^(?<n>\d+)\s*(?<u>d|day|days|h|hour|hours)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DurationPattern();
}
